using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    // Store both progress and timelines in the transactional signal graph.
    // A failed callback must not leave a running task or a changed start time.
    internal sealed partial record SignalGraph
    {
        internal ImmutableDictionary<SignalTarget, AnimationController> Controllers { get; init; } =
            ImmutableDictionary<SignalTarget, AnimationController>.Empty;
        internal ImmutableDictionary<(SignalTarget Target, AnimationVariable Variable), Progress> Tracks { get; init; } =
            ImmutableDictionary<(SignalTarget, AnimationVariable), Progress>.Empty;
        // Starting an identical timeline still replaces the instance examined by the current frame.
        internal ImmutableSortedDictionary<ulong, Timeline> Active { get; init; } =
            ImmutableSortedDictionary<ulong, Timeline>.Empty.WithComparers(null, ReferenceEqualityComparer.Instance);
        internal ImmutableList<ulong> ActiveOrder { get; init; } = [];
        internal double? LastFrame { get; init; }

        internal SignalGraph WithoutTimeline(ulong id)
        {
            var active = Active.Remove(id);
            return ReferenceEquals(active, Active) ? this : this with {
                Active = active,
                ActiveOrder = ActiveOrder.Remove(id),
            };
        }
    }

    internal sealed class Progress(RuntimeUpdates owner, ulong id, ISignal<double> source) : IReadOnlySignal<double>
    {
        internal ulong Id => id;
        internal ISignal<double> Source => source;
        // Keep the public computed signal lazy. Controller reads must not
        // initialize it or deliver a pending recomputation to its subscribers.
        private Derived<double> Signal => field ??= new(owner, () => source.Value, this);
        public double Value => Signal.Value;
        public double Peek() => Signal.Peek();
        public IDisposable Subscribe(Action listener)
        {
            ((ISource)source).CheckSubscription();
            return Signal.Subscribe(listener);
        }
    }

    internal sealed record Timeline(SignalTarget Target, Progress Track, double StartMs, double Duration,
        double From, AnimationStartOptions Options);
    private ulong nextTrack;

    internal IAnimationController Animation(SignalTarget target)
    {
        CheckActive();
        if (Graph.Controllers.TryGetValue(target, out var controller)) return controller;
        controller = new(this, target);
        Graph = Graph with { Controllers = Graph.Controllers.Add(target, controller) };
        return controller;
    }

    internal sealed class AnimationController(RuntimeUpdates owner, SignalTarget target) : IAnimationController
    {
        private Progress? Find(AnimationVariable variable)
        {
            owner.CheckActive();
            ArgumentNullException.ThrowIfNull(variable);
            if (owner.Graph.Controllers.GetValueOrDefault(target) != this)
                throw new ObjectDisposedException(nameof(IAnimationController));
            return owner.Graph.Tracks.GetValueOrDefault((target, variable));
        }

        private Progress Ensure(AnimationVariable variable)
        {
            if (Find(variable) is { } track) return track;
            var runtime = owner;
            var key = (target, variable);
            track = new(owner, checked(++owner.nextTrack), owner.Create(0d));
            runtime.ScopeSources([track.Source], () => runtime.Graph.Tracks.GetValueOrDefault(key) == track);
            owner.Graph = owner.Graph with { Tracks = owner.Graph.Tracks.Add(key, track) };
            return track;
        }

        private void Invalidate() => owner.Invalidate(target);

        public IReadOnlySignal<double> Signal(AnimationVariable variable) => Ensure(variable);
        public bool Running(AnimationVariable variable) =>
            Find(variable) is { } track && owner.Graph.Active.ContainsKey(track.Id);

        public void Start(AnimationVariable variable, AnimationStartOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (!double.IsFinite(options.Duration) || !double.IsFinite(options.To) ||
                options.From is { } start && !double.IsFinite(start) ||
                options.Repeat is { } repeat && !Enum.IsDefined(repeat))
                throw new ArgumentOutOfRangeException(nameof(options));
            var track = Ensure(variable);
            var from = options.From ?? track.Source.Peek();
            track.Source.Value = from;
            var graph = owner.Graph;
            // A listener can close the target while observing the starting value.
            if (!ReferenceEquals(graph.Tracks.GetValueOrDefault((target, variable)), track)) return;
            var now = NativeEntryPoint.FrameTime ?? owner.nowMs;
            var timeline = new Timeline(target, track, now, Math.Max(1, Math.Floor(options.Duration)), from, options);
            owner.Graph = graph with {
                Active = graph.Active.SetItem(track.Id, timeline),
                ActiveOrder = graph.Active.ContainsKey(track.Id) ? graph.ActiveOrder : graph.ActiveOrder.Add(track.Id),
                LastFrame = graph.Active.IsEmpty ? now : graph.LastFrame,
            };
            Invalidate();
        }

        public void Stop(AnimationVariable variable)
        {
            if (Find(variable) is not { } track || !owner.Graph.Active.ContainsKey(track.Id)) return;
            owner.Graph = owner.Graph.WithoutTimeline(track.Id);
            Invalidate();
        }

        public void Set(AnimationVariable variable, double value)
        {
            if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
            var track = Ensure(variable);
            owner.Graph = owner.Graph.WithoutTimeline(track.Id);
            if (SignalValuesEqual(track.Source.Peek(), value)) return;
            track.Source.Value = value;
            Invalidate();
        }
    }

    internal void ReanchorAnimations(string windowId, double nowMs)
    {
        CheckActive();
        var target = new SignalTarget(windowId);
        foreach (var (id, timeline) in Graph.Active) {
            // A progress listener may stop or replace a later timeline.
            if (timeline.Target != target || !ReferenceEquals(Graph.Active.GetValueOrDefault(id), timeline)) continue;
            Graph = Graph with { Active = Graph.Active.SetItem(id, timeline with { StartMs = nowMs }) };
            timeline.Track.Source.Value = timeline.From;
        }
    }

    private void AdvanceAnimations(double now)
    {
        if (Graph.Active.IsEmpty || Graph.LastFrame >= now) return;
        Graph = Graph with { LastFrame = now };
        // Take the order for this frame, then read each timeline when its turn comes.
        foreach (var id in Graph.ActiveOrder) {
            if (!Graph.Active.TryGetValue(id, out var timeline)) continue;
            var options = timeline.Options;
            var raw = Math.Max(0, now - timeline.StartMs) / timeline.Duration;
            var cycle = raw % 2;
            var progress = options.Repeat switch {
                AnimationRepeatMode.Loop => raw - Math.Floor(raw),
                AnimationRepeatMode.PingPong => cycle <= 1 ? cycle : 2 - cycle,
                _ => Math.Min(1, raw),
            };
            var eased = options.Easing?.Invoke(progress) ?? progress;
            if (!ReferenceEquals(Graph.Active.GetValueOrDefault(id), timeline)) continue;
            if (!double.IsFinite(eased)) eased = progress;
            var next = timeline.From + (options.To - timeline.From) * eased;
            var finished = options.Repeat is null && (raw >= 1 || Math.Abs(next - options.To) <= 1e-4);
            timeline.Track.Source.Value = finished ? options.To : next;
            // The final write notifies while running. Completion then retires
            // this entry even if a listener restarted it during the write.
            if (finished) Graph = Graph.WithoutTimeline(id);
        }
    }
}
