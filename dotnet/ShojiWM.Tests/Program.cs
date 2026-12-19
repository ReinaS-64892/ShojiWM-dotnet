using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using ShojiWM;
using ShojiWM.Desktop;
using ShojiWM.Example;
using ShojiWM.Runtime;
using ShojiWM.Wire;

// BCL-only executable test harness: any failed assertion makes the process fail.
var passed = 0;
void Test(string name, Action test)
{
    test();
    Console.WriteLine($"PASS {name}");
    passed++;
}
void Check(bool condition, string message = "assertion failed")
{
    if (!condition) throw new InvalidOperationException(message);
}
void Throws(Action action)
{
    try { action(); }
    catch (JsonException) { return; }
    throw new InvalidOperationException("expected JsonException");
}
void ThrowsDisposed(Action action)
{
    try { action(); }
    catch (ObjectDisposedException) { return; }
    throw new InvalidOperationException("expected ObjectDisposedException");
}
string Json<T>(T value) => JsonSerializer.Serialize(value, WireJson.Options);
T Parse<T>(string value) => JsonSerializer.Deserialize<T>(value, WireJson.Options)!;
var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "window.json"));
var snapshot = Parse<WaylandWindowSnapshot>(fixture);
if (args.Contains("--measure")) { ArenaMeasurements.Run(snapshot); return; }
var context = new EvaluationContext(1234, new Dictionary<string, WaylandOutputSnapshot>(), new Dictionary<string, RuntimeInputDeviceSnapshot>());
EvaluateRequest Evaluate(WaylandWindowSnapshot? window = null) => new(window ?? snapshot, (window ?? snapshot).Id, context);
EvaluatePreviewRequest Preview(WaylandWindowSnapshot? window = null) => new(window ?? snapshot, (window ?? snapshot).Id, context);
EvaluateCandidatePreviewRequest CandidatePreview() => new(snapshot, snapshot.Id, context);
EvaluateCachedRequest Cached() => new(snapshot, snapshot.Id, context);
InvokeHandlerRequest Invoke(string handler, string window = "1") => new(window, handler, context);
string Failure(Action call) { try { call(); } catch (Exception e) { return e.Message; } throw new Exception("operation unexpectedly succeeded"); }
IEnumerable<WireDecorationNode> Nodes(WireDecorationNode node) => new[] { node }.Concat(node.Children.SelectMany(Nodes));

Test("generated snapshot roundtrip and enum spellings", () =>
{
    var again = Parse<WaylandWindowSnapshot>(Json(snapshot));
    Check(again.Title == "Kitty 日本語" && again.AppId == "kitty" && again.IsFocused);
    Check(again.Rect.X == 0.5 && again.Decoration.Mode == WindowDecorationModeSnapshot.Server);
    Check(Json(WindowDecorationProtocolSnapshot.KdeServerDecoration) == "\"kde-server-decoration\"");
    Check(Json(OutputTransformSnapshot.Rotate90) == "\"rotate-90\"");
    Check(Json(OutputSubpixelSnapshot.HorizontalRgb) == "\"horizontal-rgb\"");
    Check(Json(WaylandWindowAction.ScheduleAnimation) == "\"scheduleAnimation\"");
    Throws(() => Parse<WindowDecorationModeSnapshot>("\"bogus\""));
    Throws(() => Parse<WindowDecorationModeSnapshot>("7"));
});

Test("layer lifecycle, snapshot isolation and output usable area", () =>
{
    var builder = new ConfigurationBuilder();
    var updates = builder.Updates;
    var layers = builder.Layer;
    var events = new List<string>();
    using (var initial = updates.Begin()) {
        builder.Events.CreateLayer += layer => events.Add("+" + layer.Id + "/" + layers.List.Count);
        builder.Events.UpdateLayer += layer => events.Add("=" + layer.Id);
        builder.Events.DestroyLayer += layer => events.Add("-" + layer.Id);
        var output = new WaylandOutputSnapshot {
            Name = "screen", Enabled = true, Scale = 2, Position = new() { X = -90, Y = 5 },
            Resolution = new() { Width = 1600, Height = 900, RefreshRate = 60 },
            AvailableModes = [], Transform = default, Subpixel = default, DetectedSubpixel = default,
        };
        builder.Outputs.Sync(new(context with {
            Displays = new Dictionary<string, WaylandOutputSnapshot> { [output.Name] = output },
        }, null));
        initial.Complete();
    }
    var panel = new WaylandLayerSnapshot {
        Id = "panel", OutputName = "screen", Layer = LayerKindSnapshot.Top,
        Position = new() { X = 1, Y = 2, Width = 3, Height = 4 },
        Anchor = new() { Top = true, Left = true, Right = true, Bottom = false },
        ExclusiveZone = new() { Mode = LayerZoneMode.Exclusive, Size = 30 },
        Margin = new() { Left = 0, Top = 0, Right = 0, Bottom = 0 },
        DesiredSize = new() { Width = 0, Height = 30 }, KeyboardInteractivity = default,
    };
    var edge = panel with { Id = "edge", ExclusiveEdge = LayerEdgeSnapshot.Left };
    var corner = panel with { Id = "corner", Anchor = panel.Anchor with { Right = false } };
    var other = panel with { Id = "other", OutputName = "other" };
    void Sync(params WaylandLayerSnapshot[] snapshots) {
        using var call = updates.Begin();
        updates.SyncLayers([.. snapshots]);
        call.Complete();
    }
    Sync(panel, edge, corner, other);
    Check(events.SequenceEqual(["+panel/4", "+edge/4", "+corner/4", "+other/4"]));
    Check(layers.ForOutput("screen").Count == 3 && layers.UsableArea("unknown") is null);
    Check(layers.UsableArea("screen") is { X: -60, Y: 35, Width: 770, Height: 420 });
    Check(layers.ReservedInsets("screen", s => s.Id != "edge") == new LayerInsets(30, 0, 0, 0));
    var prior = layers.Current;
    events.Clear();
    panel = panel with { Position = panel.Position with { X = 9 }, Anchor = panel.Anchor with { } };
    Sync(panel, edge, corner, other);
    Check(events.Count == 0 && layers.Current["panel"].Position.X == 9 && prior["panel"].Position.X == 1);
    panel = panel with { ExclusiveZone = panel.ExclusiveZone with { Size = 700 } };
    edge = edge with { ExclusiveEdge = LayerEdgeSnapshot.Right };
    corner = corner with { Anchor = corner.Anchor with { Top = false } };
    Sync(panel, edge, corner, other with { OutputName = "third" });
    Check(events.SequenceEqual(["=panel", "=edge", "=corner", "=other"]));
    Check(layers.UsableArea("screen") is { Height: 0, Width: 740 });
    using (updates.Begin()) updates.SyncLayers([]);
    Check(layers.List.Count == 4);
    events.Clear();
    Sync();
    Sync();
    using (updates.Begin())
        Check(Failure(() => layers.Animation(panel)).Contains("no longer active"));
    Check(events.SequenceEqual(["-panel", "-edge", "-corner", "-other"]));
    Check(layers.List.Count == 0);
});

Test("live layer fields track only changed sources, roll back and detach across ID reuse", () =>
{
    var builder = new ConfigurationBuilder();
    var updates = builder.Updates;
    var layers = builder.Layer;
    var panel = new WaylandLayerSnapshot {
        Id = "panel", OutputName = "screen", Layer = LayerKindSnapshot.Top,
        Position = new() { X = 1, Y = 2, Width = 100, Height = 30 },
        Anchor = new() { Top = true, Left = true, Right = true, Bottom = false },
        ExclusiveZone = new() { Mode = LayerZoneMode.Exclusive, Size = 30 },
        Margin = new() { Left = 0, Top = 0, Right = 0, Bottom = 0 },
        DesiredSize = new() { Width = 0, Height = 30 }, KeyboardInteractivity = default,
    };
    LayerSignals live = null!;
    int updatesSeen = 0, effects = 0;
    using (var call = updates.Begin()) {
        builder.Events.CreateLayer += layer => live = layers.Signals(layer);
        builder.Events.UpdateLayer += layer => {
            Check(live.OutputName.Value == layer.OutputName);
            updatesSeen++;
        };
        builder.Events.DestroyLayer += layer => {
            Check(ReferenceEquals(live, layers.Signals(layer)));
            Check(live.PositionX.Peek() == layer.Position.X);
        };
        updates.SyncLayers([panel]);
        Check(live.PositionX is not ISignal<int> && live.Id.Value == "panel");
        live.PositionX.Subscribe(static () => { });
        updates.Effect(() => {
            _ = (live.Anchor.Value, live.Margin.Value, live.ExclusiveZone.Value, live.DesiredSize.Value);
            effects++;
        });
        updates.BeginRender();
        _ = live.Position.X;
        updates.EndRender("panel");
        updates.BeginRender();
        _ = live.Position.Y;
        updates.EndLayerRender("mirror");
        call.Complete();
    }
    var position = live.Position;
    var moved = panel with { Position = panel.Position with { X = 90, Y = 91 } };
    using (updates.Begin()) {
        updates.SyncLayers([moved]);
        Check(position.X == 90 && position.Y == 91);
    }
    Check(position.X == 1 && position.Y == 2);
    using (var call = updates.Begin()) {
        updates.SyncLayers([Parse<WaylandLayerSnapshot>(Json(panel))]);
        Check(call.Complete() is null && effects == 1);
    }
    using (var call = updates.Begin()) {
        updates.SyncLayers([panel with { Position = panel.Position with { Y = 91 } }]);
        Check(call.Complete() is { DirtyWindowIds: [], DirtyLayerIds: ["mirror"] });
    }
    using (var call = updates.Begin()) {
        updates.SyncLayers([moved]);
        Check(ReferenceEquals(layers.Signals(panel), live) && position.X == 90 && position.Y == 91);
        Check(call.Complete() is { DirtyWindowIds: ["panel"], DirtyLayerIds: [] });
    }
    Check(updatesSeen == 0);
    using (var call = updates.Begin()) {
        updates.SyncLayers([moved with { OutputName = "next", Margin = moved.Margin with { Top = 3 } }]);
        Check(effects == 2 && updatesSeen == 1);
        updates.SyncLayers([]);
        Check(Failure(() => layers.Signals(panel)).Contains("no longer active"));
        call.Complete();
    }
    var graph = updates.Committed.Signals;
    Check(graph.LayerSources.IsEmpty && graph.Readers.IsEmpty && graph.Reads.IsEmpty &&
        graph.Effects.IsEmpty && graph.Listeners.IsEmpty && graph.Values.IsEmpty && graph.Subscriptions.IsEmpty);
    var retired = live;
    using (var call = updates.Begin()) {
        updates.SyncLayers([panel]);
        Check(!ReferenceEquals(retired, live) && live.PositionX.Value == 1);
        ThrowsDisposed(() => retired.PositionX.Subscribe(static () => { }));
        var changes = 0;
        using (live.PositionX.Subscribe(() => changes++))
            updates.SyncLayers([moved]);
        updates.SyncLayers([panel]);
        Check(changes == 1);
        call.Complete();
    }
    Check(updates.Committed.Signals.Subscriptions.IsEmpty);
});

Test("uniform-only refresh keeps components and callbacks, rolls back and skips unchanged values", () =>
{
    var config = new UniformConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var cached = Cached() with { TreeId = first.TreeId };
    var node = first.Node.Children[0];
    var id = node.Children[0].Props.OnClick!.Handler!.Id;
    var initial = node.Props.Shader!.Input!.Shader!.Uniforms.Single();
    Check(initial.Values.Single() == 0 && config.ArrayReads == 1);
    // The same source also feeds an effect outside the decoration tree.
    Check(session.InvokeKeyBinding(new("level")).Updates is { DirtyWindowIds: ["1"], WindowScopes: [] });
    Check(Failure(() => session.Publish<EvaluateCachedRequest, int>(snapshot.Id, cached, (s, r) => {
        Check(s.EvaluateCached(r).Replacements!.Single().Props.Shader!.Input!.Shader!.Uniforms.Single().Values.Single() == 1);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    var next = session.EvaluateCached(cached);
    var changed = next.Replacements!.Single();
    Check(next.BaseTreeId == first.TreeId && next.TreeId != first.TreeId && changed.NodeId == node.NodeId);
    Check(initial.Values.Single() == 0 && changed.Props.Shader!.Input!.Shader!.Uniforms.Single().Values.Single() == 1);
    Check(next.WindowEffects!.Behind!.Effect.Input!.Shader!.Uniforms.Single().Values.Single() == 1);
    Check(first.WindowEffects!.Behind!.Effect.Input!.Shader!.Uniforms.Single().Values.Single() == 0);
    Check(changed.Children[0] == node.Children[0] && config.Roots == 1 && config.Renders == 1 && config.ArrayReads == 1);
    cached = cached with { TreeId = next.TreeId };
    session.InvokeKeyBinding(new("same"));
    Check(session.EvaluateCached(cached).ReuseTree && config.Renders == 1);
    Check(session.InvokeKeyBinding(new("resize")).Updates!.WindowScopes.Single().NodeIds.Single() == node.NodeId);
    var resized = session.EvaluateCached(cached);
    var shader = resized.Replacements!.Single().Props.Shader!;
    Check(shader.Pipeline[0].Shader!.Uniforms.Single().Values.Count == 4 && config.ArrayReads == 2);
    Check(shader.Input!.Shader!.Uniforms.Single().Values.Single() == 1);
    Check(session.InvokeHandler(Invoke(id)).Invoked && config.Clicked == 1);
    session.WindowClosed(new(snapshot.Id));
    Check(session.InvokeKeyBinding(new("level")).Updates is { RuntimeDirty: true, DirtyWindowIds: [], DirtyLayerIds: [] });
});

Test("uniform component arrays switch dependencies even when the new values match", () =>
{
    var config = new ComponentArrayConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var cached = Cached() with { TreeId = first.TreeId };
    List<float> Points(WireDecorationNode node) => node.Props.Shader!.Input!.Shader!.Uniforms.Single().Values;
    Check(Points(first.Node).SequenceEqual([0f, 1f]));
    Check(session.InvokeKeyBinding(new("switch")).Updates is not null);
    Check(session.EvaluateCached(cached).ReuseTree);
    Check(session.InvokeKeyBinding(new("old")).Updates is { RuntimeDirty: true, DirtyWindowIds: ["1"], DirtyLayerIds: [] });
    Check(session.InvokeKeyBinding(new("next")).Updates is not null);
    var changed = session.EvaluateCached(cached);
    Check(Points(changed.Node).SequenceEqual([0f, 2f]) && Points(first.Node).SequenceEqual([0f, 1f]));
    cached = cached with { TreeId = changed.TreeId };
    session.InvokeKeyBinding(new("resize"));
    Check(Points(session.EvaluateCached(cached).Node).SequenceEqual([0f, 2f, 1f, 2f]));
    Check(config.Renders == 1);
    session.WindowClosed(new(snapshot.Id));
    Check(session.InvokeKeyBinding(new("next")).Updates is { RuntimeDirty: true, DirtyWindowIds: [], DirtyLayerIds: [] });
});

Test("mixed shader components snapshot their bindings and validate on every read", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var component = updates.Create(.5f);
    ShaderUniformScalar[] values = [1, new(component), 0];
    var vector = ShaderUniform.Vector("tint", values);
    var array = ShaderUniform.ComponentArray("weights", 1, values);
    values[1] = 9;
    var first = vector.Values;
    component.Value = .75f;
    Check(first.SequenceEqual([1f, .5f, 0f]));
    Check(array.Values.SequenceEqual([1f, .75f, 0f]));
    Check(Failure(() => ShaderUniform.ComponentArray("pairs", 2, values).Validate()).Contains("dimensions"));
    component.Value = float.NaN;
    Check(Failure(() => vector.Validate()).Contains("non-finite"));
});

Test("held decoration still applies shared shader inputs and defers ordinary text", () =>
{
    var config = new UniformConfig { Shared = true };
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    session.InvokeKeyBinding(new("hold"));
    var update = session.InvokeKeyBinding(new("level"));
    Check(update.Updates!.WindowScopes.Single().NodeIds.SequenceEqual([first.Node.Children[0].NodeId!]));
    var result = session.EvaluateCached(Cached() with { TreeId = first.TreeId });
    Check(result.Node.Children[1].Props.Text == "0" && config.Renders == 1);
    Check(result.Replacements!.Single().Props.Shader!.Input!.Shader!.Uniforms.Single().Values.Single() == 1);
    Check(session.InvokeKeyBinding(new("release")).Updates is { DirtyWindowIds: ["1"], WindowScopes: [] });
    var released = session.EvaluateCached(Cached() with { TreeId = result.TreeId });
    Check(released.Node.Children[1].Props.Text == "1" && config.Renders == 2);
});

Test("shader signal snapshots isolate nested stages, texture inputs and uniform arrays", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var level = updates.Create(.25f);
    var values = updates.Create(new[] { 1f, 2f, 3f, 4f });
    var module = new ShaderModule {
        Path = "inner.glsl",
        Uniforms = [ShaderUniform.Value("level", level), ShaderUniform.Array("points", 2, values)],
    };
    var input = EffectInput.FromShader(module);
    var unit = new CompiledEffect { Input = input };
    var shader = new CompiledEffect {
        Pipeline = [
            EffectStage.Unit(unit),
            EffectStage.FromShader(new() {
                Path = "outer.glsl", Uniforms = [ShaderUniform.Vector("tint", 4, values)],
                Textures = [new() { Name = "image", Input = input }],
            }),
        ],
    };
    var node = new ShaderEffect { Shader = shader };
    var first = node.ToWire((_, _) => "").Props.Shader!;
    level.Value = .75f;
    values.Value[0] = 9;
    var second = node.ToWire((_, _) => "").Props.Shader!;
    Check(first.Pipeline[0].Effect!.Input!.Shader!.Uniforms[0].Values.Single() == .25f);
    Check(first.Pipeline[1].Shader!.Textures[0].Input.Shader!.Uniforms[1].Values[0] == 1);
    Check(second.Pipeline[0].Effect!.Input!.Shader!.Uniforms[0].Values.Single() == .75f);
    Check(second.Pipeline[1].Shader!.Uniforms.Single().Values.SequenceEqual([9f, 2f, 3f, 4f]));
    values.Value = [0, 1, 2];
    Check(Failure(() => node.ToWire((_, _) => "")).Contains("dimensions"));
    level.Value = float.NaN;
    Check(Failure(() => node.ToWire((_, _) => "")).Contains("non-finite"));
});

Test("effect snapshots freeze nested padding and read only the selected refresh policy", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var padding = updates.Create(4);
    var dirty = updates.Create(false);
    var node = new ShaderEffect { Shader = new() {
        Refresh = EffectRefresh.Always,
        DirtyWhenSignal = dirty.Map<bool, bool>(_ => throw new Exception("inactive dirty condition")),
        DamagePaddingSignal = padding.Map<int, int>(_ => throw new Exception("inactive damage padding")),
        Pipeline = [EffectStage.Unit(new() {
            CapturePaddingSignal = padding, DamagePaddingSignal = padding.Map(n => n + 1),
            Refresh = EffectRefresh.Manual, ManualBase = EffectRefresh.Damage, DirtyWhenSignal = dirty,
            Pipeline = [EffectStage.Noise()],
        })],
    } };
    CompiledEffect Read() => node.ToWire((_, _) => "").Props.Shader!.Pipeline.Single().Effect!;
    var first = Read();
    padding.Value = 7;
    dirty.Value = true;
    Check(first is { CapturePadding: 4, DamagePadding: 5, DirtyWhen: false,
        CapturePaddingSignal: null, DamagePaddingSignal: null, DirtyWhenSignal: null });
    Check(Read() is { CapturePadding: 7, DamagePadding: 8, DirtyWhen: true });
});

Test("invalid shader descriptors fail before crossing the ABI", () =>
{
    string Reject(CompiledEffect effect) => Failure(() => AbiConvert.WriteEvaluate(new(
        new ShaderEffect { Shader = effect }.ToWire((_, _) => ""), [])));
    Check(Reject(new() { Pipeline = [EffectStage.FromShader(new() {
        Path = "test.glsl", Uniforms = [ShaderUniform.Array("pairs", 2, 1, 2, 3)],
    })] }).Contains("dimensions"));
    Check(Reject(new() { Input = EffectInput.FromShader(new() {
        Path = "test.glsl", Uniforms = [ShaderUniform.Value("a", 1), ShaderUniform.Value("a", 2)],
    }) }).Contains("duplicate"));
    Check(Reject(new() { Pipeline = [new() { Operation = EffectOperation.RenderTo }] }).Contains("RenderTo"));
    var recursive = new CompiledEffect();
    recursive.Pipeline.Add(EffectStage.Unit(recursive));
    Check(Reject(recursive).Contains("depth"));
});

Test("animation easing matches upstream presets, flat tangents and overshoot", () =>
{
    // Reference samples from packages/shoji_wm/src/easing.ts.
    void Sample(AnimationEasing curve, double expected, double x = .25) {
        var options = new AnimationStartOptions { Duration = 100, Easing = curve };
        Check(Math.Abs(options.Easing!(x) - expected) < 1e-12);
        Check(curve.Sample(-1) == 0 && curve.Sample(2) == 1);
        Check(curve.Sample(double.PositiveInfinity) == 0 && curve.Sample(double.NaN) == 0);
    }
    Sample(AnimationEasing.Linear, .25);
    Sample(AnimationEasing.Ease, .40851059301560033);
    Sample(AnimationEasing.EaseIn, .09346465099396767);
    Sample(AnimationEasing.EaseOut, .378138130826099);
    Sample(AnimationEasing.EaseInOut, .12916190056878776);
    Sample(AnimationEasing.EaseOutCubic, .7648647197493043);
    Sample(AnimationEasing.EaseInOutCubic, .07079657971776984);
    Sample(AnimationEasing.EaseOutExpo, .8256230475093821);
    Sample(AnimationEasing.CubicBezier(1, 0, 0, 1), .4796656856004894, .49999);
    Sample(AnimationEasing.CubicBezier(.2, 2, .4, 2), 1.6395527643131247, .5);
});

Test("animation signals are lazy and coalesce frame notifications until read", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    updates.Tick(new() { NowMs = 0, Due = [] });
    var controller = updates.Animation(new("window"));
    var variable = new AnimationVariable();
    var signal = controller.Signal(variable);
    var calls = 0;
    signal.Subscribe(() => calls++);
    controller.Set(variable, 2);
    Check(calls == 0 && signal.Peek() == 2 && calls == 1);
    controller.Start(variable, new() { Duration = 10, To = 4 });
    updates.Tick(new() { NowMs = 2, Due = [] });
    updates.Tick(new() { NowMs = 4, Due = [] });
    Check(calls == 2 && signal.Value == 2.8 && calls == 3);
    updates.Tick(new() { NowMs = 10, Due = [] });
    Check(calls == 4 && signal.Peek() == 4 && calls == 5);
    controller.Signal(new()).Subscribe(() => calls++);
    updates.ForgetWindow("window");
    call.Complete();
    var graph = updates.Committed.Signals;
    Check(graph.Subscriptions.IsEmpty && graph.Observations.IsEmpty && graph.Listeners.IsEmpty);
});

Test("animation tracks isolate owners, retarget, loop, stop and roll back", () =>
{
    var updates = new RuntimeUpdates();
    var fade = new AnimationVariable("fade");
    var other = new AnimationVariable("fade");
    var frames = 0;
    void Tick(double now) => updates.Tick(new() { NowMs = now, Due = [] });
    IAnimationController window, layer;
    IReadOnlySignal<double> progress, layerProgress;
    using (var call = updates.Begin()) {
        Tick(10.5);
        window = updates.Animation(new("shared"));
        layer = updates.Animation(new("shared", true));
        progress = window.Signal(fade);
        layerProgress = layer.Signal(fade);
        progress.Subscribe(static () => { });
        layerProgress.Subscribe(static () => { });
        Check(progress is not ISignal<double> && ReferenceEquals(progress, window.Signal(fade)));
        Check(!ReferenceEquals(progress, window.Signal(other)));
        window.Start(fade, new() { Duration = 10.9, From = -2, To = 2, Easing = t => { frames++; return t * t; } });
        layer.Start(fade, new() { Duration = 10, Repeat = AnimationRepeatMode.PingPong });
        Check(call.Complete() is { Animating: true, DirtyWindowIds: ["shared"], DirtyLayerIds: ["shared"] });
    }
    using (var call = updates.Begin()) {
        Tick(10.5);
        Check(frames == 0);
        Tick(15.5);
        Tick(15.5);
        Check(frames == 1 && progress.Value == -1 && layer.Signal(fade).Value == .5);
        window.Start(fade, new() { Duration = 20, To = 3, Easing = _ => double.NaN });
        call.Complete();
    }
    using (updates.Begin()) {
        window.Set(fade, 90);
        layer.Stop(fade);
    }
    using (var call = updates.Begin()) {
        Tick(25.5);
        Check(window.Running(fade) && progress.Value == 1 && layer.Signal(fade).Value == .5);
        Tick(35.5);
        Check(!window.Running(fade) && progress.Value == 3);
        window.Start(other, new() { Duration = 10, Repeat = AnimationRepeatMode.Loop });
        Tick(48);
        Check(window.Signal(other).Value == .25);
        window.Stop(other);
        Tick(50);
        Check(window.Signal(other).Value == .25);
        window.Set(other, 7);
        Check(window.Signal(other).Value == 7);
        updates.ForgetLayer("shared");
        Check(Failure(() => layer.Signal(fade)).Contains("disposed"));
        Check(window.Signal(fade).Value == 3);
        window.Start(fade, new() { Duration = 10, Repeat = AnimationRepeatMode.Loop });
        updates.ForgetWindow("shared");
        Check(call.Complete() is { Animating: false });
    }
    Check(updates.Committed.Signals.Active.IsEmpty && updates.Committed.Signals.Tracks.IsEmpty);
    Check(updates.Committed.Signals.Values.IsEmpty && updates.Committed.Signals.Subscriptions.IsEmpty);
    using (var call = updates.Begin()) {
        var reopenedWindow = updates.Animation(new("shared"));
        var reopenedLayer = updates.Animation(new("shared", true));
        var currentWindowProgress = reopenedWindow.Signal(fade);
        var currentLayerProgress = reopenedLayer.Signal(fade);
        ThrowsDisposed(() => progress.Subscribe(static () => { }));
        ThrowsDisposed(() => layerProgress.Subscribe(static () => { }));
        Check(currentWindowProgress.Peek() == 0 && currentLayerProgress.Peek() == 0);
        int windowChanges = 0, layerChanges = 0;
        using (currentWindowProgress.Subscribe(() => windowChanges++))
        using (currentLayerProgress.Subscribe(() => layerChanges++)) {
            reopenedWindow.Set(fade, 1);
            reopenedLayer.Set(fade, 2);
        }
        reopenedWindow.Set(fade, 2);
        reopenedLayer.Set(fade, 3);
        Check(windowChanges == 1 && layerChanges == 1);
        call.Complete();
    }
    Check(updates.Committed.Signals.Subscriptions.IsEmpty);
});

Test("active animation frames keep start order across restarts and rollback", () =>
{
    var updates = new RuntimeUpdates();
    var a = new AnimationVariable("a");
    var b = new AnimationVariable("b");
    var c = new AnimationVariable("c");
    var frames = new List<string>();
    IAnimationController animation;
    using (var call = updates.Begin()) {
        animation = updates.Animation(new("window"));
        _ = animation.Signal(a);
        _ = animation.Signal(b);
        _ = animation.Signal(c);
        Start(c, "c");
        Start(b, "b");
        Start(a, "a");
        Frame(10, "c", "b", "a");
        call.Complete();
    }
    using (var call = updates.Begin()) {
        Start(b, "b restarted", duration: 20);
        Frame(20, "c", "b restarted", "a");

        animation.Stop(c);
        Start(c, "c resumed");
        Frame(30, "b restarted", "a", "c resumed");
        Check(!animation.Running(b));

        Start(b, "b resumed");
        Frame(40, "a", "c resumed", "b resumed");
        call.Complete();
    }
    using (updates.Begin()) {
        animation.Stop(a);
        Start(a, "a rolled back");
        animation.Stop(c);
    }
    using (var call = updates.Begin()) {
        Frame(50, "a", "c resumed", "b resumed");
        call.Complete();
    }

    void Start(AnimationVariable variable, string name, double duration = 200) =>
        animation.Start(variable, new() { Duration = duration, From = 0, To = 1, Easing = progress => {
            frames.Add(name);
            return progress;
        } });

    void Frame(double now, params string[] expected)
    {
        frames.Clear();
        updates.Tick(new() { NowMs = now, Due = [] });
        Check(frames.SequenceEqual(expected), string.Join(", ", frames));
    }
});

Test("animation frames use the latest timeline for each scheduled entry", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var animation = updates.Animation(new("window"));
    var first = new AnimationVariable("first");
    var restarted = new AnimationVariable("restarted");
    var stopped = new AnimationVariable("stopped");
    var added = new AnimationVariable("added");
    var frames = new List<(string Name, double Progress)>();
    animation.Start(first, new() { Duration = 100, Easing = progress => {
        frames.Add(("first", progress));
        if (progress == .25) {
            Start(restarted, "new timeline");
            animation.Stop(stopped);
            Start(added, "added");
        }
        return progress;
    } });
    Start(restarted, "old timeline");
    Start(stopped, "stopped");

    updates.Tick(new() { NowMs = 25, Due = [] });
    Check(frames.SequenceEqual([("first", .25), ("new timeline", 0d)]));
    Check(!animation.Running(stopped) && animation.Running(added));
    frames.Clear();
    updates.Tick(new() { NowMs = 50, Due = [] });
    Check(frames.SequenceEqual([("first", .5), ("new timeline", .25), ("added", .25)]));
    call.Complete();

    void Start(AnimationVariable variable, string name) =>
        animation.Start(variable, new() { Duration = 100, Easing = progress => {
            frames.Add((name, progress));
            return progress;
        } });
});

Test("animation progress notifications see the running state before timeline changes", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var animation = updates.Animation(new("window"));
    var variable = new AnimationVariable("progress");
    var progress = animation.Signal(variable);
    Check(progress.Peek() == 0);
    var notifications = new List<(double Value, bool Running)>();
    progress.Subscribe(() => notifications.Add((progress.Peek(), animation.Running(variable))));

    animation.Start(variable, new() { From = 10, To = 20, Duration = 50 });
    Check(notifications.SequenceEqual([(10d, false), (10d, false)]));
    Check(animation.Running(variable));
    notifications.Clear();

    updates.Tick(new() { NowMs = 50, Due = [] });
    Check(notifications.SequenceEqual([(20d, true), (20d, true)]));
    Check(!animation.Running(variable) && progress.Peek() == 20);
    call.Complete();
});

Test("completion retires a synchronous restart and start cannot resurrect a closed target", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var controller = updates.Animation(new("window"));
    var variable = new AnimationVariable();
    var progress = controller.Signal(variable);
    controller.Start(variable, new() { Duration = 10 });
    Check(progress.Peek() == 0);
    var restarted = false;
    using (progress.Subscribe(() => {
        controller.Start(variable, new() { Duration = 50, To = 2 });
        restarted = true;
    })) updates.Tick(new() { NowMs = 10, Due = [] });
    Check(restarted && !controller.Running(variable) && progress.Peek() == 1);

    progress.Subscribe(() => updates.ForgetWindow("window"));
    controller.Start(variable, new() { Duration = 10, From = 2 });
    call.Complete();
    var graph = updates.Committed.Signals;
    Check(graph.Tracks.IsEmpty && graph.Active.IsEmpty && graph.ActiveOrder.IsEmpty && graph.Subscriptions.IsEmpty);
});

Test("setting animation progress treats a change in zero sign as dirty", () =>
{
    var updates = new RuntimeUpdates();
    var variable = new AnimationVariable("progress");
    IAnimationController controller;
    IReadOnlySignal<double> progress;
    using (var call = updates.Begin()) {
        controller = updates.Animation(new("window"));
        progress = controller.Signal(variable);
        updates.BeginRender();
        _ = progress.Value;
        updates.EndRender("window");
        call.Complete();
    }
    var negativeZero = BitConverter.Int64BitsToDouble(long.MinValue);
    Set(0, dirty: false);
    Set(negativeZero, dirty: true);
    Set(negativeZero, dirty: false);
    Set(0, dirty: true);

    void Set(double value, bool dirty)
    {
        using var call = updates.Begin();
        controller.Set(variable, value);
        Check(BitConverter.DoubleToInt64Bits(progress.Peek()) == BitConverter.DoubleToInt64Bits(value));
        var result = call.Complete();
        if (dirty) Check(result is { DirtyWindowIds: ["window"] });
        else Check(result is null);
    }
});

Test("initial preview animations reanchor once before the first committed render", () =>
{
    var config = new PreconfiguredAnimationConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    WireUpdates? Tick(double now) => session.SchedulerTick(new(new() { NowMs = now, Due = [], FrameOnly = true })).Updates;
    EvaluateRequest RenderAt(ulong now) => Evaluate() with { Context = context with { NowMs = now } };

    Tick(1000);
    var preview = session.EvaluatePreview(Preview() with { Context = context with { NowMs = 1000 } });
    Check(preview.ManagedWindow is { Transform.TranslateX: 10 } && config.FirstCommitValues.Count == 0);
    Check(Tick(1050) is { RuntimeDirty: false, DirtyWindowIds: ["1"], WindowScopes: [{ NodeIds: [] }] });
    Check(config.Progress.Peek() == 50);

    Check(Failure(() => session.Publish<EvaluateRequest, int>(snapshot.Id, RenderAt(1060), (s, request) => {
        Check(s.Evaluate(request).ManagedWindow is { Transform.TranslateX: 10 });
        throw new InvalidOperationException("encoding rejected");
    })) == "encoding rejected");
    Check(config.FirstCommitValues.SequenceEqual([10]) && config.Progress.Peek() == 50);
    Tick(1075);
    Check(config.Progress.Peek() == 70);

    Check(session.Evaluate(RenderAt(2000)).ManagedWindow is { Transform.TranslateX: 10 });
    Check(config.FirstCommitValues.SequenceEqual([10, 10]));
    Tick(2025);
    Check(config.Progress.Peek() == 30);
    Check(session.Evaluate(RenderAt(2040)).ManagedWindow is { Transform.TranslateX: 30 });
    Check(config.FirstCommitValues.SequenceEqual([10, 10]));
    Tick(2050);
    Check(config.Progress.Peek() == 50);
});

Test("reanchoring respects animation ownership and synchronous retargeting", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var window = updates.Animation(new("one"));
    var layer = updates.Animation(new("one", IsLayer: true));
    var other = updates.Animation(new("two"));
    var first = new AnimationVariable("first");
    var second = new AnimationVariable("second");
    var stopped = new AnimationVariable("stopped");
    foreach (var owner in new[] { window, layer, other })
        owner.Start(first, new() { Duration = 100 });
    window.Start(second, new() { Duration = 100 });
    window.Start(stopped, new() { Duration = 100 });
    updates.Tick(new() { NowMs = 50, Due = [] });
    window.Stop(stopped);
    Check(window.Signal(first).Peek() == .5);
    using (window.Signal(first).Subscribe(() => window.Start(second, new() { Duration = 100, From = 20, To = 40 })))
        updates.ReanchorAnimations("one", 50);
    updates.Tick(new() { NowMs = 75, Due = [] });
    Check(window.Signal(first).Peek() == .25 && window.Signal(second).Peek() == 25);
    Check(window.Signal(stopped).Peek() == .5 && !window.Running(stopped));
    Check(layer.Signal(first).Peek() == .75 && other.Signal(first).Peek() == .75);
    call.Complete();
});

Test("failed close releases the last animation and clears native polling", () =>
{
    var updates = new RuntimeUpdates();
    using (var call = updates.Begin()) {
        updates.Animation(new("closing")).Start(new(), new() { Duration = 100 });
        Check(call.Complete() is { Animating: true });
    }
    updates.ReleaseClosedWindow("closing");
    using var frame = updates.Begin();
    updates.Tick(new() { NowMs = 10, Due = [], FrameOnly = true });
    Check(frame.Complete() is { Animating: false });
});

Test("window animation tracks sample signals once per schedule without mutating queued actions", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var actions = new List<RuntimeWindowAction>();
    var window = new WaylandWindow(snapshot, actions.Add);
    var distance = updates.Create(20d);
    var target = updates.Create(100d);
    int reads = 0;
    var animation = new WindowAnimation {
        RectSignal = updates.Computed(() => new RectAnimation {
            From = new() { X = distance.Value, Y = 0, Width = 320, Height = 240 },
            To = new() { X = target.Value, Y = 10, Width = 640, Height = 480 },
            Duration = 123.8,
        }),
        OffsetSignal = distance.Map(x => {
            reads++;
            return new OffsetAnimation { To = new() { X = -x, Y = 5 }, Duration = 50 };
        }),
        Opacity = new() { To = 0, Duration = 20 },
        OpacitySignal = distance.Map(x => x == 0 ? null : new OpacityAnimation {
            From = x / 100, To = 1, Duration = x,
        }),
    };
    Check(reads == 0);
    window.ScheduleAnimation(animation);
    distance.Value = 0;
    target.Value = 200;
    window.ScheduleAnimation(animation);
    Check(reads == 2 && actions.Count == 2);
    Check(actions[0].Animation is {
        Rect: { From.X: 20, To.X: 100, Duration: 123 }, Offset: { To.X: -20, From: null },
        Opacity: { From: .2, To: 1, Duration: 20 },
    });
    Check(actions[1].Animation is { Rect: { From.X: 0, To.X: 200 }, Offset.To.X: 0, Opacity: null });
    distance.Value = double.NaN;
    Check(Failure(() => window.ScheduleAnimation(animation)).Contains("Duration"));
    Check(reads == 3 && actions.Count == 2);
});

Test("window animations validate tracks before emitting actions", () =>
{
    var actions = new List<RuntimeWindowAction>();
    var window = new WaylandWindow(snapshot, actions.Add);
    Check(Failure(() => window.ScheduleAnimation(new() {
        Offset = new() { To = new() { X = 0, Y = 0 }, Duration = 10, Mode = ManagedWindowAnimationMode.Multiply },
    })).Contains("Multiply"));
    Check(Failure(() => window.ScheduleAnimation(new() {
        Opacity = new() { To = 0, Duration = double.NaN },
    })).Contains("Duration"));
    Check(actions.Count == 0);
    window.ScheduleAnimation(new() {
        Channel = "fade", Opacity = new() { To = .4, Duration = -2, Mode = ManagedWindowAnimationMode.Sub },
    });
    window.CancelAnimation();
    Check(actions[0].Animation is { Channel: "fade", Opacity: { Duration: 1, Mode: ManagedWindowAnimationMode.Sub } });
    Check(actions[1] is { Action: WaylandWindowAction.CancelAnimation, Channel: null, Animation: null });
});

Test("optional and null properties; Rust icon bytes remain number arrays", () =>
{
    var noApp = Parse<WaylandWindowSnapshot>(fixture.Replace("\"appId\": \"kitty\",", ""));
    Check(noApp.AppId is null && !Json(noApp).Contains("appId"));
    Check(Parse<WaylandWindowSnapshot>(fixture.Replace("\"kitty\"", "null")).AppId is null);
    Check(Parse<WireStyle>("{}").Width is null && Parse<WireStyle>("{\"width\":null}").Width is null);
    var icon = new WindowIconSnapshot { Bytes = [0, 128, 255] };
    Check(Json(icon) == "{\"bytes\":[0,128,255]}");
});

Test("font weights preserve numeric and named values", () =>
{
    foreach (var name in new[] { "normal", "medium", "semibold", "bold" }) {
        var style = Parse<WireStyle>(Json(new Style { FontWeight = name }));
        Check(style.FontWeight?.Keyword == name);
    }
    Check(Parse<WireStyle>(Json(new Style { FontWeight = 550 })).FontWeight?.Number == 550);
    Check(Parse<WireStyle>("{}").FontWeight is null);
    foreach (var invalid in new[] { "-1", "65536", "1.5", "\"heavy\"", "{}", "true" })
        Throws(() => Parse<FontWeight>(invalid));
});

Test("composition, styles and untagged unions roundtrip", () =>
{
    var style = Parse<WireStyle>(Json(new Style { Width = 28, FontFamily = "sans", Border = new() { Px = 1, Color = "#fff" } }));
    Check(style.Width?.Pixels == 28 && style.FontFamily?.Names[0] == "sans");
    Check(Parse<Dimension>("\"unsupported-keyword\"").Keyword == "unsupported-keyword");
    var action = Parse<ClickDescriptor>(Json(new ClickDescriptor(WireWindowAction.Close)));
    Check(action.Action == WireWindowAction.Close);
    Check(Parse<ClickDescriptor>(Json(new ClickDescriptor("handler-42"))).Handler?.Id == "handler-42");
    Throws(() => Parse<ClickDescriptor>("{\"kind\":\"wrong\",\"id\":\"1\"}"));
    using var session = new RuntimeSession(new ExampleConfig());
    var tree = Parse<WireDecorationNode>(Json(session.Evaluate(Evaluate(snapshot)).Node));
    Check(tree.Kind == "WindowBorder" && Nodes(tree).Count(node => node.Kind == "Window") == 1);
    Check(Nodes(tree).Single(node => node.Kind == "Label").Props.Text!.Contains(snapshot.Title));
});

Test("default window composition renders chrome, interaction and client-decoration policy", () =>
{
    using var session = new RuntimeSession(new DefaultCompositionConfig());
    session.LifecycleEnable(new("initial"));
    var tree = session.Evaluate(Evaluate()).Node;
    Check(tree is {
        Kind: "WindowBorder", Children: [{
            Kind: "Box", Props.Direction: "column", Children: [
                { Kind: "Box", Props.Direction: "row", Children: [
                    { Kind: "AppIcon" }, { Kind: "Label" }, { Kind: "Box" }, { Kind: "Button" },
                ] },
                { Kind: "Window" },
            ],
        }],
    });
    Check(tree.Props.Style is { Background: "#101319", BorderRadius: 20, Border: { Px: 2, Color: "#d7ba7d" } });
    var titlebar = tree.Children[0].Children[0];
    var barStyle = titlebar.Props.Style;
    Check(barStyle.Height?.Pixels == 30 && barStyle is { PaddingX: 20, Gap: 8, AlignItems: "center", Background: "#1f2430" });
    var icon = titlebar.Children[0].Props.Style;
    Check(icon.Width?.Pixels == 16 && icon.Height?.Pixels == 16);
    var title = titlebar.Children[1].Props;
    Check(title.Text == snapshot.Title && title.Style is { Color: "#f5f7fa", FontSize: 13 } && title.Style.FontWeight?.Number == 600);
    Check(titlebar.Children[2].Props.Style.FlexGrow == 1);
    var close = titlebar.Children[3].Props;
    Check(close.Style.Width?.Pixels == 18 && close.Style.Height?.Pixels == 18);
    Check(close.Style is { BorderRadius: 9, Background: "#8a1c1c", Border: { Px: 1, Color: "#f5f7fa" } });
    Check(close.OnClick is { Action: WireWindowAction.Close, Handler: null });
    ChangeButtonState(close.OnHoverChange!.TrueId, "#b32626");
    ChangeButtonState(close.OnActiveChange!.TrueId, "#d63b3b");
    ChangeButtonState(close.OnActiveChange!.FalseId, "#b32626");
    ChangeButtonState(close.OnHoverChange!.FalseId, "#8a1c1c");

    var json = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
    json["isFocused"] = false;
    json["title"] = "Renamed";
    var unfocused = Render();
    Check(unfocused.Props.Style.Border is { Color: "#4f5666" });
    Check(unfocused.Children[0].Children[0].Props.Style.Background == "#2a2f3a");
    Check(Nodes(unfocused).Single(node => node.Kind == "Label").Props is { Text: "Renamed", Style.Color: "#c9d1d9" });
    Check(CloseButton(unfocused).Style.Border is { Px: 0, Color: "#f5f7fa" });

    var decoration = json["decoration"]!;
    decoration["mode"] = "client";
    decoration["configuredMode"] = "client";
    decoration["clientPreference"] = "server";
    Check(Render() is { Kind: "Window", Children.Count: 0 });
    decoration["configuredMode"] = "server";
    decoration["clientPreference"] = "client";
    Check(Render() is { Kind: "Window", Children.Count: 0 });
    decoration["clientPreference"] = "server";
    Check(Render() is { Kind: "WindowBorder" });

    WireDecorationNode Render() => session.EvaluateCached(Cached() with {
        Snapshot = Parse<WaylandWindowSnapshot>(json.ToJsonString()),
    }).Node;

    WireProps CloseButton(WireDecorationNode node) => Nodes(node).Single(child => child.Kind == "Button").Props;

    void ChangeButtonState(string handler, string background)
    {
        var result = session.InvokeHandler(Invoke(handler));
        Check(result is { Invoked: true, Node: not null, Actions.Count: 0 });
        Check(CloseButton(result.Node!).Style.Background == background);
    }
});

Test("keyed decoration paths reject duplicates and distinguish interaction callbacks", () =>
{
    var duplicate = new Box { Children = [new ClientWindow { Key = "a" }, new ClientWindow { Key = "a" }] };
    Check(Failure(() => duplicate.ToWire((id, _) => id)).Contains("duplicate"));
    var calls = new List<bool>();
    var handlers = new Dictionary<string, Action>();
    var tree = new Box {
        Id = "outer", OnHoverChange = calls.Add,
        Children = [new Label { Text = "abc", OnActiveChange = calls.Add }],
    }.ToWire((id, handler) => { handlers.Add(id, handler); return id; });
    Check(tree.Children[0].NodeId == "root.Label[0]" && handlers.Count == 4);
    handlers[tree.Props.OnHoverChange!.TrueId]();
    handlers[tree.Children[0].Props.OnActiveChange!.FalseId]();
    Check(calls.SequenceEqual([true, false]));
});

Test("desktop keys operate on the focused visible window and preserve workspace assignments", () =>
{
    using var session = new RuntimeSession(new DesktopConfig());
    session.LifecycleEnable(new("initial"));
    CheckWorkspaces(session.ReadConfiguration(new(context, null)).Updates, "1");
    Check(session.Evaluate(Evaluate()).ManagedWindow is { WorkspaceName: "1", Visible: true });
    Check(session.Evaluate(Evaluate(Window("2", focused: false))).ManagedWindow is { WorkspaceName: "1", Visible: true });

    CheckAction(Key("focus-next-window"), "2", WaylandWindowAction.Focus);
    session.EvaluateCached(new(Window("1", focused: false), "1", context));
    session.EvaluateCached(new(Window("2", focused: true), "2", context));
    CheckAction(Key("toggle-maximize"), "2", WaylandWindowAction.Maximize);
    CheckAction(Key("toggle-fullscreen"), "2", WaylandWindowAction.Fullscreen);
    CheckAction(Key("close-window"), "2", WaylandWindowAction.Close);

    var moved = Key("workspace-move-3");
    CheckAction(moved, "1", WaylandWindowAction.Focus);
    Check(moved.Updates?.Workspace is null);
    Check(Managed("1") is { WorkspaceName: "1", Visible: true });
    Check(Managed("2") is { WorkspaceName: "3", Visible: false, Interactive: false });
    // Exercise key handling before the compositor reports the requested focus change.
    foreach (var id in new[] { "close-window", "toggle-maximize", "toggle-fullscreen", "workspace-move-4" })
        Check(Key(id) is { Invoked: true, Actions.Count: 0 });
    Check(Managed("2") is { WorkspaceName: "3", Visible: false });
    CheckAction(Key("focus-next-window"), "1", WaylandWindowAction.Focus);

    var selected = Key("workspace-select-3");
    CheckWorkspaces(selected.Updates, "3");
    CheckAction(selected, "2", WaylandWindowAction.Focus);
    Check(Managed("1") is { WorkspaceName: "1", Visible: false });
    Check(Managed("2") is { WorkspaceName: "3", Visible: true });
    CheckAction(Key("close-window"), "2", WaylandWindowAction.Close);

    var persisted = session.CaptureReloadState();
    Check(persisted is { Count: > 0 });
    using (var replacement = new RuntimeSession(new DesktopConfig())) {
        replacement.LifecycleEnable(new("reload"), persisted);
        CheckWorkspaces(replacement.ReadConfiguration(new(context, null)).Updates, "3");
        Check(replacement.Evaluate(Evaluate(Window("1", focused: false))).ManagedWindow is {
            WorkspaceName: "1", Visible: false, Interactive: false,
        });
        Check(replacement.Evaluate(Evaluate(Window("2", focused: true))).ManagedWindow is {
            WorkspaceName: "3", Visible: true, Interactive: true,
        });
    }

    Check(session.WindowClosed(new("2")).Invoked);
    Check(Key("close-window") is { Invoked: true, Actions.Count: 0 });

    KeyBindingResult Key(string id) => session.InvokeKeyBinding(new(id));
    WireManagedWindow? Managed(string id) => session.EvaluateCached(new(null, id, context)).ManagedWindow;

    WaylandWindowSnapshot Window(string id, bool focused)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
        json["id"] = id;
        json["isFocused"] = focused;
        return Parse<WaylandWindowSnapshot>(json.ToJsonString());
    }

    void CheckAction(KeyBindingResult result, string id, WaylandWindowAction action) =>
        Check(result.Invoked && result.Actions.Count == 1 && result.Actions[0].WindowId == id && result.Actions[0].Action == action);

    void CheckWorkspaces(WireUpdates? updates, string active)
    {
        var group = updates?.Workspace?.Groups.Single();
        Check(group is { Id: "desk", Outputs.Count: 0 });
        Check(group!.Workspaces.Select(workspace => workspace.Id).SequenceEqual(["1", "2", "3", "4"]));
        Check(group.Workspaces.Single(workspace => workspace.Active).Id == active);
    }
});

Test("desktop requests focus on the first commit of an unfocused new workspace window", () =>
{
    using var session = new RuntimeSession(new DesktopConfig());
    session.LifecycleEnable(new("initial"));
    Check(session.InvokeKeyBinding(new("workspace-select-3")) is { Invoked: true, Actions.Count: 0 });

    var first = UnfocusedWindow("1");
    Check(session.EvaluatePreview(Preview(first)) is {
        ManagedWindow: { WorkspaceName: "3", Visible: true }, Actions.Count: 0,
    });
    Check(session.EvaluatePreview(Preview(first)).Actions.Count == 0);
    Check(session.Evaluate(Evaluate(first)) is {
        ManagedWindow: { WorkspaceName: "3", Visible: true },
        Actions: [{ WindowId: "1", Action: WaylandWindowAction.Focus }],
    });
    Check(session.Evaluate(Evaluate(first)).Actions.Count == 0);

    session.EvaluateCached(Cached() with { Snapshot = snapshot });
    var second = UnfocusedWindow("2");
    Check(session.Evaluate(Evaluate(second)) is {
        ManagedWindow: { WorkspaceName: "3", Visible: true }, Actions.Count: 0,
    });

    var persisted = session.CaptureReloadState();
    Check(persisted is { Count: > 0 });
    using var replacement = new RuntimeSession(new DesktopConfig());
    replacement.LifecycleEnable(new("reload"), persisted);
    Check(replacement.EvaluatePreview(Preview(first)).Actions.Count == 0);
    Check(replacement.Evaluate(Evaluate(first)) is {
        ManagedWindow: { WorkspaceName: "3", Visible: true }, Actions.Count: 0,
    });
    Check(replacement.Evaluate(Evaluate(UnfocusedWindow("3"))) is {
        ManagedWindow: { WorkspaceName: "3", Visible: true },
        Actions: [{ WindowId: "3", Action: WaylandWindowAction.Focus }],
    });

    WaylandWindowSnapshot UnfocusedWindow(string id)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
        json["id"] = id;
        json["isFocused"] = false;
        return Parse<WaylandWindowSnapshot>(json.ToJsonString());
    }
});

Test("example reuses a tree only while title, application and focus match", () =>
{
    using var session = new RuntimeSession(new ExampleConfig());
    var first = session.Evaluate(Evaluate());
    Check(first.TreeId != 0);
    var cached = Cached() with { TreeId = first.TreeId };
    Check(session.EvaluateCached(cached).ReuseTree);
    var json = Json(snapshot);
    foreach (var change in new[] {
        json.Replace("Kitty", "Changed"),
        json.Replace("kitty", "other"),
        json.Replace("\"isFocused\":true", "\"isFocused\":false"),
    }) {
        var update = session.EvaluateCached(cached with { Snapshot = Parse<WaylandWindowSnapshot>(change) });
        Check(!update.ReuseTree && update.TreeId != cached.TreeId);
        var restored = session.EvaluateCached(cached);
        Check(!restored.ReuseTree && restored.TreeId != update.TreeId);
        cached = cached with { TreeId = restored.TreeId };
        Check(session.EvaluateCached(cached).ReuseTree);
    }
});

Test("cached ABI sends one changed label and resynchronizes on stale IDs or root changes", () =>
{
    using var session = new RuntimeSession(new ExampleConfig());
    var first = session.Evaluate(Evaluate());
    var changed = Parse<WaylandWindowSnapshot>(Json(snapshot).Replace("Kitty", "新しいタイトル"));
    var request = Cached() with { Snapshot = changed, TreeId = first.TreeId };
    Check(Failure(() => session.Publish<EvaluateCachedRequest, int>(snapshot.Id, request, (s, r) => {
        var failed = s.EvaluateCached(r);
        Check(failed.BaseTreeId == first.TreeId);
        throw new InvalidOperationException("encoding failed");
    })) == "encoding failed");
    var update = session.EvaluateCached(request);
    Check(update.BaseTreeId == first.TreeId && update.Replacements is [{ Kind: "Label" }]);
    ArenaTests.CheckDelta(update);
    var stale = session.EvaluateCached(request);
    Check(stale.BaseTreeId == 0 && !stale.ReuseTree && stale.Replacements.Count == 0);
    var focus = Parse<WaylandWindowSnapshot>(Json(changed).Replace("\"isFocused\":true", "\"isFocused\":false"));
    var root = session.EvaluateCached(Cached() with { Snapshot = focus, TreeId = stale.TreeId });
    Check(root.BaseTreeId == 0 && !root.ReuseTree && root.Replacements.Count == 0);
});

Test("callback IDs stable across render and isolated from preview/window close", () =>
{
    using var session = new RuntimeSession(new ExampleConfig());
    string Handler(WireDecorationNode tree) => Nodes(tree).Single(node => node.Kind == "Button").Props.OnClick!.Handler!.Id;
    var id = Handler(session.Evaluate(Evaluate(snapshot)).Node!);
    Check(id == Handler(session.EvaluateCached(Cached()).Node!));
    session.EvaluatePreview(Preview(snapshot));
    var invoked = session.InvokeHandler(Invoke(id));
    Check(invoked.Invoked == true && invoked.Node is not null);
    Check(invoked.Actions.Single().Action == WaylandWindowAction.Close && invoked.Actions[0].WindowId == snapshot.Id);
    Check(session.InvokeHandler(Invoke("unknown")).Invoked == false);
    session.WindowClosed(new("1"));
    Check(session.InvokeHandler(Invoke(id)).Invoked == false);
});

Test("initial previews defer actions for other windows until delivery or close", () =>
{
    var other = Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", "\"id\": \"2\""));
    var preview = Preview();
    var otherRender = Evaluate(other);
    const string rejected = "encoding rejected";

    IReadOnlyList<RuntimeWindowAction> Tick(RuntimeSession session) =>
        session.SchedulerTick(new(new() { NowMs = context.NowMs, Due = [] })).Actions;

    void CheckPreviewAction(IReadOnlyList<RuntimeWindowAction> actions) =>
        Check(actions is [{ Action: WaylandWindowAction.Focus }] && actions[0].WindowId == snapshot.Id);

    void CheckDeferredAction(IReadOnlyList<RuntimeWindowAction> actions) =>
        Check(actions is [{ Action: WaylandWindowAction.Close }] && actions[0].WindowId == other.Id);

    void WithKnownWindow(Action<RuntimeSession> test)
    {
        using var session = new RuntimeSession(new PreviewActionConfig(snapshot.Id, other.Id));
        session.LifecycleEnable(new("initial"));
        Check(session.Evaluate(otherRender).Actions.Count == 0);
        test(session);
    }

    void WithPendingAction(Action<RuntimeSession> test) => WithKnownWindow(session => {
        CheckPreviewAction(session.EvaluatePreview(preview).Actions);
        test(session);
    });

    Func<RuntimeSession, IReadOnlyList<RuntimeWindowAction>>[] deliveries = [
        session => session.Evaluate(Evaluate()).Actions,
        session => session.EvaluatePreview(Preview(other)).Actions,
        Tick,
    ];
    foreach (var deliver in deliveries)
        WithPendingAction(session => {
            Check(session.EvaluatePreview(preview).Actions.Count == 0);
            Check(session.EvaluateCandidatePreview(new(other, other.Id, context)).Actions.Count == 0);
            Check(session.SchedulerTick(new(new() { NowMs = context.NowMs, Due = [], FrameOnly = true })).Actions.Count == 0);
            Check(session.InvokeKeyBinding(new("missing")).Actions.Count == 0);
            CheckDeferredAction(deliver(session));
            Check(deliver(session).Count == 0 && Tick(session).Count == 0);
        });

    WithKnownWindow(session => {
        Check(Failure(() => session.Publish<EvaluatePreviewRequest, int>(snapshot.Id, preview, (s, r) => {
            CheckPreviewAction(s.EvaluatePreview(r).Actions);
            throw new InvalidOperationException(rejected);
        })) == rejected);
        Check(Tick(session).Count == 0);
        CheckPreviewAction(session.EvaluatePreview(preview).Actions);
        Check(Failure(() => session.Publish<EvaluateRequest, int>(other.Id, otherRender, (s, r) => {
            CheckDeferredAction(s.Evaluate(r).Actions);
            throw new InvalidOperationException(rejected);
        })) == rejected);
        CheckDeferredAction(session.Evaluate(otherRender).Actions);
        Check(Tick(session).Count == 0);
    });

    WithPendingAction(session => {
        var first = session.Evaluate(Evaluate());
        CheckDeferredAction(first.Actions);
        var handler = first.Node.Props.OnClick!.Handler!.Id;
        CheckPreviewAction(session.InvokeHandler(Invoke(handler)).Actions);
        Check(session.InvokeKeyBinding(new("restore")).Actions is [
            { WindowId: "2", Action: WaylandWindowAction.Close },
            { WindowId: "2", Action: WaylandWindowAction.Maximize },
        ]);
        Check(Tick(session).Count == 0);
    });

    WithPendingAction(session => {
        session.WindowClosed(new(snapshot.Id));
        Check(Tick(session) is [
            { WindowId: "2", Action: WaylandWindowAction.Close },
            { WindowId: "2", Action: WaylandWindowAction.Focus },
        ]);
    });

    WithPendingAction(session => {
        Check(session.WindowClosed(new(other.Id)) is { Invoked: true, Actions.Count: 0 });
        Check(Tick(session).Count == 0 && session.Evaluate(otherRender).Actions.Count == 0);
    });
});

Test("window actions follow registration order and reject retired window handles", () =>
{
    var config = new OrderedWindowActionConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    EvaluateRequest ForWindow(string id) =>
        Evaluate(Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", $"\"id\": \"{id}\"")));

    var first = ForWindow("2");
    session.Evaluate(first);
    session.Evaluate(Evaluate());
    session.Evaluate(ForWindow("3"));
    CheckOrder("2", "1", "3");

    var retired = config.Windows["2"];
    Check(session.WindowClosed(new(retired.Id)).Invoked);
    CheckRetired();
    session.Evaluate(first);
    Check(!ReferenceEquals(retired, config.Windows["2"]));
    CheckOrder("1", "3", "2");
    CheckRetired();
    Check(session.StartClose(new(retired.Id)) is {
        Invoked: true, CloseDurationMs: 0, Actions: [{ WindowId: "2", Action: WaylandWindowAction.FinalizeClose }],
    });

    void CheckOrder(params string[] registered)
    {
        config.Send = () => {
            foreach (var id in new[] { "3", "1", "2" }) config.Windows[id].Focus();
            foreach (var id in new[] { "3", "1", "2" }) config.Windows[id].Close();
        };
        var reply = session.InvokeKeyBinding(new("send"));
        var expected = registered.SelectMany(id => new[] {
            (id, WaylandWindowAction.Focus), (id, WaylandWindowAction.Close),
        });
        Check(reply.Invoked && reply.Actions.Select(action => (action.WindowId, action.Action)).SequenceEqual(expected));
    }

    void CheckRetired()
    {
        config.Send = () => {
            ThrowsDisposed(retired.Focus);
            ThrowsDisposed(retired.Close);
            ThrowsDisposed(() => retired.ScheduleAnimation(new() {
                Opacity = new() { To = 0, Duration = 50 },
            }));
            ThrowsDisposed(() => retired.CancelAnimation("fade"));
            ThrowsDisposed(() => retired.SetCloseAnimationDuration(100));
        };
        Check(session.InvokeKeyBinding(new("send")) is { Invoked: true, Actions.Count: 0 });
    }
});

Test("preview delegates do not replace live delegates; removed handlers are released", () =>
{
    var config = new HandlerConfig();
    using var session = new RuntimeSession(config);
    var tree = session.Evaluate(Evaluate(snapshot)).Node!;
    var handler = Nodes(tree).Single(node => node.Kind == "Button").Props.OnClick!.Handler!.Id;
    var preview = session.EvaluatePreview(Preview(snapshot));
    Check(preview.Actions.Count == 0);
    session.InvokeHandler(Invoke(handler));
    Check(config.LiveClicks == 1 && config.PreviewClicks == 0);
    config.ShowButton = false;
    session.Evaluate(Evaluate(snapshot));
    Check(session.InvokeHandler(Invoke(handler)).Invoked == false);
});

Test("rejected native renders preserve the visible callback and cached snapshot", () =>
{
    var config = new RejectedRenderConfig();
    using var session = new RuntimeSession(config);
    var id = session.Evaluate(Evaluate()).Node.Children[0].Props.OnClick!.Handler!.Id;
    var changed = Parse<WaylandWindowSnapshot>(Json(snapshot).Replace("Kitty", "Changed"));
    Check(changed.Title != snapshot.Title);
    config.Reject = true;
    Check(Failure(() => session.Publish(snapshot.Id, Evaluate(changed),
        static (s, r) => AbiConvert.WriteEvaluate(s.Evaluate(r)))).Contains("FontWeight"));
    Check(Failure(() => session.Publish(snapshot.Id, new EvaluateCachedRequest(null, snapshot.Id, context),
        static (s, r) => AbiConvert.WriteEvaluate(s.EvaluateCached(r)))).Contains("FontWeight"));
    Check(config.LastTitle == snapshot.Title);
    Check(Failure(() => session.Publish(snapshot.Id, Invoke(id),
        static (s, r) => AbiConvert.WriteInvokeHandler(s.InvokeHandler(r)))).Contains("FontWeight"));
    config.Reject = false;
    Check(session.InvokeHandler(Invoke(id)).Invoked);
    Check(config.Clicks.SequenceEqual([false, false]));
    session.WindowClosed(new(snapshot.Id));
    config.Reject = true;
    Check(Failure(() => session.Publish(snapshot.Id, Evaluate(),
        static (s, r) => AbiConvert.WriteEvaluate(s.Evaluate(r)))).Contains("FontWeight"));
    Check(Failure(() => session.EvaluateCached(new(null, snapshot.Id, context))).Contains("known windowId"));
});

Test("handler IDs cannot invoke another window's delegate", () =>
{
    using var session = new RuntimeSession(new ExampleConfig());
    var another = Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", "\"id\": \"2\""));
    var tree = session.Evaluate(Evaluate(snapshot)).Node!;
    var id = Nodes(tree).Single(node => node.Kind == "Button").Props.OnClick!.Handler!.Id;
    session.Evaluate(Evaluate(another));
    var response = session.InvokeHandler(Invoke(id, "2"));
    Check(response.Invoked == false && response.Actions.Count == 0);
});

Test("rectangle fields combine with a bound rectangle and reject incomplete placement", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var size = updates.Create(64d);
    var x = updates.Create(-8.5);
    var rect = updates.Create(new ManagedWindowRectSnapshot { X = 0, Y = 7, Width = 20, Height = 10 });
    var root = new ManagedWindow {
        Rect = new() { X = 1, Y = 2, Width = 3, Height = 4 },
        Signals = new() { Rect = rect, RectX = x, RectWidth = size },
    };
    var before = new WireManagedWindow(root);
    size.Value = 32;
    Check(before.Rect is { X: -8.5, Y: 7, Width: 64, Height: 10 });
    Check(new WireManagedWindow(root).Rect is { Width: 32 });
    Check(new WireManagedWindow(new() {
        Signals = new() {
            Rect = rect.Map<ManagedWindowRectSnapshot, ManagedWindowRectSnapshot>(_ => throw new Exception("unused rect")),
            RectX = x, RectY = x, RectWidth = size, RectHeight = size,
        },
    }).Rect is { X: -8.5, Y: -8.5, Width: 32, Height: 32 });
    Check(Failure(() => new WireManagedWindow(new() { Signals = new() { RectX = x } })).Contains("Partial rectangle"));
});

Test("placement handlers preserve the tree across rejection and restore full replies on input changes", () =>
{
    var config = new PlacementConfig(false);
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var click = Invoke(Nodes(first.Node).Single(n => n.Kind == "Button").Props.OnClick!.Handler!.Id);
    Check(Failure(() => session.Publish<InvokeHandlerRequest, int>(snapshot.Id, click, (s, r) => {
        var result = s.InvokeHandler(r);
        Check(result is { Invoked: true, Node: null, ManagedWindow.Rect.X: 11 });
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(config.Opened!.Rect.X == 10);
    Check(session.InvokeHandler(click) is { Invoked: true, Node: null, ManagedWindow.Rect.X: 11 });
    Check(session.EvaluateCached(Cached() with { TreeId = first.TreeId }).ReuseTree);
    config.Managed = false;
    Check(session.InvokeHandler(click) is { Invoked: true, Node.Kind: "Window" });
    Check(!session.InvokeHandler(click).Invoked);
});

Test("window rect follows cached placement, rollback and removal", () => CheckPlacement(false));
Test("rectangle field signals follow cached placement, rollback and removal", () => CheckPlacement(true));
void CheckPlacement(bool fields)
{
    var config = new PlacementConfig(fields);
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var retained = config.Opened!;
    Check(config.RenderRect == snapshot.Rect);
    var position = retained.Position;
    var expected = snapshot.Position;
    Check((position.X, position.Y, position.Width, position.Height) ==
        (expected.X, expected.Y, expected.Width, expected.Height));
    Check(retained.Rect is { X: 10, Y: 20, Width: 300, Height: 200 });
    Check(config.EffectRect == retained.Rect && retained.Signals.Rect.Peek() == snapshot.Rect);
    Check(first.Updates?.DirtyWindowIds.Count is null or 0);
    session.EvaluatePreview(Preview());
    Check(retained.Rect.X == 10 && config.RenderRect == snapshot.Rect);
    Check(session.InvokeKeyBinding(new("move")).Updates is { WindowScopes: [{ NodeIds: [] }] });
    var cached = Cached() with { TreeId = first.TreeId };
    Check(Failure(() => session.Publish<EvaluateCachedRequest, int>(snapshot.Id, cached, (s, r) => {
        Check(s.EvaluateCached(r).ReuseTree && retained.Rect.X == 35);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(retained.Rect.X == 10);
    Check(session.EvaluateCached(cached).ReuseTree && retained.Rect.X == 35);
    var json = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
    json["position"]!["x"] = 111;
    json["rect"]!["x"] = 222;
    var moved = Parse<WaylandWindowSnapshot>(json.ToJsonString());
    session.Evaluate(Evaluate(moved));
    Check(config.RenderRect!.X == 35 && retained.Rect.X == 35 && retained.Position.X == 111);
    Check(retained.Signals.Rect.Peek().X == 222 && retained.Snapshot.Rect == snapshot.Rect);
    config.Managed = false;
    session.Evaluate(Evaluate(moved));
    Check(retained.Rect.X == 222 && config.EffectRect == moved.Rect);
    config.Managed = true;
    session.Evaluate(Evaluate(moved));
    session.WindowClosed(new(snapshot.Id));
    Check(config.ClosedRect!.X == 35);
    session.Evaluate(Evaluate());
    Check(config.RenderRect == snapshot.Rect && config.Opened != retained);
}

Test("typed window state shares event and render values while isolating identical key names", () =>
{
    var config = new TypedStateConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var request = new WindowMinimizeRequest(snapshot, new() {
        Minimized = true, Timestamp = 42, Source = WindowStateRequestSourceSnapshot.ClientCsd,
    });
    Check(session.WindowMinimize(request).Invoked);
    var original = config.LastWindow!;
    var saved = config.LastSignal!;
    Check(saved.Peek() && config.Created == 1);
    Check(session.EvaluatePreview(Preview()).ManagedWindow is { Visible: false });
    var first = session.Evaluate(Evaluate());
    Check(first.ManagedWindow is { Visible: false } && first.Node.Props.Text == "1:False:legacy");
    Check(config.Created == 1 && ReferenceEquals(saved, config.LastSignal));
    var other = Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", "\"id\": \"2\""));
    var second = session.Evaluate(Evaluate(other));
    Check(second.ManagedWindow is { Visible: true } && second.Node.Props.Text == "2:False:legacy");
    Check(config.Created == 2 && !ReferenceEquals(saved, config.LastSignal));
    var restore = new WindowMinimizeRequest(snapshot, new() {
        Minimized = false, Timestamp = 43, Source = WindowStateRequestSourceSnapshot.Api,
    });
    Check(Failure(() => session.Publish<WindowMinimizeRequest, int>(snapshot.Id, restore, (s, r) => {
        s.WindowMinimize(r);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(saved.Peek());
    Check(session.WindowMinimize(restore).Updates is { DirtyWindowIds: ["1"], WindowScopes: [{ NodeIds: [] }] });
    Check(session.EvaluateCached(Cached()).ManagedWindow is { Visible: true });
    config.Retained = original;
    config.RetainedSignal = saved;
    session.WindowClosed(new(snapshot.Id));
    Check(session.Evaluate(Evaluate()).ManagedWindow is { Visible: true });
    Check(config.Created == 3 && !ReferenceEquals(saved, config.LastSignal));
    Check(Failure(() => session.InvokeKeyBinding(new("old-window"))).Contains("disposed"));
    Check(Failure(() => session.InvokeKeyBinding(new("old-signal"))).Contains("disposed"));
    Check(Failure(() => session.InvokeKeyBinding(new("cycle"))).Contains("Circular"));
});

Test("closed window state is released even if the listener or native result fails", () =>
{
    var config = new WindowStateConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    session.Evaluate(Evaluate());
    session.Evaluate(Evaluate());
    Check(config.Created == 1);
    var close = new WindowClosedRequest(snapshot.Id);
    Check(Failure(() => session.WindowClosed(close)).Contains("listener failure"));
    session.Evaluate(Evaluate());
    Check(config.Created == 2);
    config.Fail = false;
    Check(Failure(() => session.Publish<WindowClosedRequest, bool>(null, close, static (s, r) => {
        s.WindowClosed(r);
        throw new InvalidOperationException("encoding failure");
    })).Contains("encoding failure"));
    session.Evaluate(Evaluate());
    Check(config.Created == 3);
});

Test("display environment at enable determines IPC path and survives reload without env updates", () =>
{
    var builder = new ConfigurationBuilder();
    builder.Updates.Inherit(new RuntimeUpdates(), new("initial", "wayland-17", ":8"));
    using (var call = builder.Updates.Begin()) {
        Check(builder.Env.Get("DISPLAY") == ":8");
        using var server = builder.CreateIpcServer();
        Check(Path.GetFileName(server.SocketPath) == "shojiwm-wayland-17.sock");
        Check(call.Complete() is null);
    }

    var candidate = new ConfigurationBuilder();
    candidate.Updates.Inherit(builder.Updates);
    using var reload = candidate.Updates.Begin();
    Check(candidate.Env.Get("WAYLAND_DISPLAY") == "wayland-17" && candidate.Env.Get("DISPLAY") == ":8");
    candidate.Env.Set("WAYLAND_DISPLAY", "override");
    using var custom = candidate.CreateIpcServer();
    Check(Path.GetFileName(custom.SocketPath) == "shojiwm-override.sock");
    Check(reload.Complete()!.Env!.Operations.Count == 1);
});

if (OperatingSystem.IsLinux()) {
    Test("IPC reclaims abandoned sockets without disturbing files, links or live endpoints", () =>
    {
        var dir = Directory.CreateTempSubdirectory("shoji-ipc-");
        try {
            var path = Path.Combine(dir.FullName, "端末 test.sock");
            var address = new UnixDomainSocketEndPoint(path);
            void Occupied()
            {
                try { using var unexpected = IpcTransport.Bind(path); }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { return; }
                throw new Exception("IPC path was replaced");
            }
            File.WriteAllText(path, "keep");
            Occupied();
            Check(File.ReadAllText(path) == "keep");
            File.Delete(path);

            using (var bound = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) {
                bound.Bind(address);
                Occupied();
                bound.Listen(1);
                Occupied();
                Check(!bound.Poll(0, SelectMode.SelectRead));
            }

            // Moving a bound socket leaves its directory entry behind after close.
            var abandoned = Path.Combine(dir.FullName, "abandoned");
            using (var old = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) {
                old.Bind(address);
                old.Listen(1);
                File.Move(path, abandoned);
            }
            File.CreateSymbolicLink(path, abandoned);
            Occupied();
            Check(new FileInfo(path).LinkTarget == abandoned);
            File.Delete(path);
            File.Move(abandoned, path);
            using (var listener = IpcTransport.Bind(path)) {
                Check(File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                client.Connect(address);
                using var connected = listener.Socket.Accept();
                Check(connected.Connected);
            }
            Check(!File.Exists(path));
        } finally { dir.Delete(true); }
    });

    Test("IPC reload rebinds a missing socket and retiring the old generation keeps it live", () =>
    {
        var dir = Directory.CreateTempSubdirectory("shoji-ipc-");
        try {
            var path = Path.Combine(dir.FullName, "removed.sock");
            using var old = new IpcServer(path);
            using var next = new IpcServer(path);
            IpcServer.Activate([old], null);
            File.Delete(path);
            IpcServer.Activate([next], [old]);
            old.Close();
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(path));
            Check(SpinWait.SpinUntil(() => next.ClientCount == 1, 3000));
            next.Close();
            Check(!File.Exists(path));
        } finally { dir.Delete(true); }
    });

    Test("IPC close preserves a replacement path even after listener handoff", () =>
    {
        var dir = Directory.CreateTempSubdirectory("shoji-ipc-");
        try {
            var path = Path.Combine(dir.FullName, "test.sock");
            using var old = new IpcServer(path);
            using var next = new IpcServer(path);
            IpcServer.Activate([old], null);
            IpcServer.Activate([next], [old]);
            old.Close();
            Check(File.Exists(path));
            File.Delete(path);
            File.WriteAllText(path, "replacement");
            using var candidate = new IpcServer(path);
            try {
                IpcServer.Activate([candidate], [next]);
                throw new Exception("reload reused a detached listener");
            } catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { }
            next.Close();
            Check(File.ReadAllText(path) == "replacement");
        } finally { dir.Delete(true); }
    });
}

Test("IPC default path, fragmented UTF-8, malformed lines and explicit close", () =>
{
    var dir = Directory.CreateTempSubdirectory("shoji-ipc-");
    try {
        var builder = new ConfigurationBuilder();
        using var call = builder.Updates.Begin();
        builder.Env.Set("XDG_RUNTIME_DIR", dir.FullName);
        builder.Env.Set("WAYLAND_DISPLAY", "wayland-9");
        using var server = builder.CreateIpcServer();
        Check(server.SocketPath == Path.Combine(dir.FullName, "shojiwm-wayland-9.sock"));
        Check(Failure(() => builder.CreateIpcServer()).Contains("Duplicate"));
        var received = new List<string>();
        server.Handle("echo", (args, _) => {
            received.Add(args!.Value.GetString()!);
            return args;
        });
        builder.Finish();
        Check(Failure(() => builder.CreateIpcServer()).Contains("Configure"));
        IpcServer.Activate(builder.Servers, null);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Connect(new UnixDomainSocketEndPoint(server.SocketPath));
        socket.ReceiveTimeout = 3000;
        using var stream = new NetworkStream(socket);
        var data = Encoding.UTF8.GetBytes("""
            bad json
            []
            {"method":"echo","params":"日本語"}
            {"method":"echo","params":"end","id":42}

            """);
        var split = Array.IndexOf(data, (byte)0xe6) + 1;
        stream.Write(data.AsSpan(0, split));
        stream.Write(data.AsSpan(split));
        Check(SpinWait.SpinUntil(() => {
            builder.Servers.Single().Drain();
            return received.Count == 2;
        }, 3000));
        Check(server.ClientCount == 1 && received.SequenceEqual(["日本語", "end"]));
        using var reader = new StreamReader(stream);
        Check(reader.ReadLine() == """{"id":42,"result":"end"}""");
        server.Close();
        server.Close();
        Check(reader.ReadLine() is null && server.ClientCount == 0 && !File.Exists(server.SocketPath));
    } finally { dir.Delete(true); }
});

Test("debug controller merges enable defaults and skips unchanged snapshots", () =>
{
    var updates = new RuntimeUpdates();
    Check(Failure(() => updates.Profile = true).Contains("active"));
    using (var call = updates.Begin()) {
        updates.Profile = true;
        updates.FinishDebugSetup(new() { FpsCounter = true });
        Check(call.Complete() is null);
    }
    using (var call = updates.Begin()) {
        Check(updates.FpsCounter && updates.Profile);
        updates.Profile = false;
        updates.Profile = true;
        Check(call.Complete() is null);
    }
    using (var call = updates.Begin()) {
        updates.FpsCounter = false;
        Check(call.Complete()?.Debug is { FpsCounter: false, Profile: true });
    }
});

Test("live process registrations publish full snapshots and roll back rejected callbacks", () =>
{
    var updates = new RuntimeUpdates();
    var args = new[] { "old", "two words" };
    var env = new Dictionary<string, string> { ["VAR"] = "original" };
    Check(Failure(() => updates.Once("a", ProcessSpec.Exec(args))).Contains("active"));
    using (var call = updates.Begin()) {
        updates.Once("z", ProcessSpec.Exec(args) with { Environment = env });
        Check(call.Complete(includeRegistrations: false)?.ProcessEntries is null);
    }
    args[0] = "changed";
    env.Clear();
    using (updates.Begin()) {
        updates.Service("z", ProcessSpec.Shell("rejected"));
        updates.Once("discard", ProcessSpec.Exec("rejected"));
    }
    using (var call = updates.Begin()) {
        updates.Once("a", ProcessSpec.Exec("old"));
        updates.Service("a", ProcessSpec.Exec("new"));
        var delta = call.Complete();
        Check(delta?.ProcessEntries is [
            { Id: "a", Service: true, Launch.Arguments: ["new"], Restart: RestartPolicy.OnExit, Reload: ReloadPolicy.KeepIfUnchanged },
            { Id: "z", Service: false, Launch: { Arguments: ["old", "two words"], Env: [{ Value: "original" }] } },
        ]);
    }
    using (var call = updates.Begin()) {
        Check(Failure(() => updates.Service("a", ProcessSpec.Exec("bad"), (RestartPolicy)100)).Contains("policy"));
        updates.Spawn(ProcessSpec.Exec("once"));
        Check(call.Complete() is { ProcessEntries: null, Processes.Count: 1 });
    }
});

Test("reactive key bindings publish sorted snapshots and roll back discarded edits", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<string> shortcut;
    IDisposable effect;
    Check(Failure(() => updates.Unbind("a")).Contains("active"));
    using (var call = updates.Begin()) {
        shortcut = updates.Create("Alt+F1");
        updates.Bind("z", "Super", () => { }, KeyPhase.Release);
        effect = updates.Effect(() => updates.Bind("a", shortcut.Value, () => updates.Unbind("a")));
        Check(call.Complete(includeRegistrations: false)?.KeyBindings is null);
    }
    using (updates.Begin()) {
        Check(updates.Unbind("z"));
        updates.Bind("a", "Ctrl+T", () => throw new Exception());
    }
    using (var call = updates.Begin()) {
        Check(updates.InvokeKey("a"));
        Check(call.Complete()?.KeyBindings?.Entries is [{ Id: "z", On: RuntimeKeyBindingPhase.Release }]);
    }
    using (var call = updates.Begin()) {
        shortcut.Value = " Ctrl ++ F2 ";
        Check(call.Complete()?.KeyBindings?.Entries is [{ Id: "a", Shortcut: "Ctrl+F2" }, { Id: "z" }]);
    }
    using (var call = updates.Begin()) {
        effect.Dispose();
        shortcut.Value = "Alt+F3";
        Check(!updates.Unbind("missing"));
        Check(call.Complete()?.KeyBindings is null);
    }
});

Test("SSD suppression holds decoration while refreshing placement and restores a failed release", () =>
{
    foreach (var cached in new[] { false, true }) {
        var config = new SuppressionConfig(cached);
        using var session = new RuntimeSession(config);
        session.LifecycleEnable(new("initial"));
        var first = session.Evaluate(Evaluate());
        var next = Cached() with { TreeId = first.TreeId };
        Check(first.Node.Props.Text == "0" && first.ManagedWindow!.ZIndex == 0);
        session.InvokeKeyBinding(new("hold"));
        for (var i = 1; i <= 2; i++) {
            Check(session.InvokeKeyBinding(new("write")).Updates is {
                DirtyWindowIds: ["1"], WindowScopes: [{ WindowId: "1", NodeIds: [] }]
            });
            // A full transport request can precede the incremental animation frames.
            var placement = i == 1 ? session.Evaluate(Evaluate()) : session.EvaluateCached(next);
            Check(placement.TreeId == first.TreeId && (i == 1 || placement.ReuseTree));
            Check(placement.Node.Props.Text == "0" && placement.ManagedWindow!.ZIndex == i);
            Check(config.Roots == 1 && config.Effects == i + 1);
        }
        Check(Failure(() => session.Publish<InvokeKeyBindingRequest, int>(null, new("release"), (s, r) => {
            s.InvokeKeyBinding(r);
            throw new InvalidOperationException("rejected");
        })) == "rejected");
        Check(session.EvaluateCached(next).ReuseTree);
        Check(session.InvokeKeyBinding(new("release")).Updates is { DirtyWindowIds: ["1"], WindowScopes: [] });
        Check(session.InvokeKeyBinding(new("release")).Updates is null);
        var refreshed = session.EvaluateCached(next);
        Check(!refreshed.ReuseTree && refreshed.Node.Props.Text == "2" && refreshed.ManagedWindow!.ZIndex == 2);
        Check(config.Roots == (cached ? 1 : 2));
    }
});

Test("SSD suppression keeps placement-only writes off the uncached render path without scheduling a flush", () =>
{
    var config = new SuppressionConfig(false, placementOnly: true);
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    session.InvokeKeyBinding(new("hold"));
    Check(session.InvokeKeyBinding(new("write")).Updates is { WindowScopes: [{ NodeIds: [] }] });
    var moved = session.EvaluateCached(Cached() with { TreeId = first.TreeId });
    Check(moved.ReuseTree && moved.ManagedWindow!.ZIndex == 1 && config.Roots == 1);
    Check(session.InvokeKeyBinding(new("release")).Updates is null);
    session.Evaluate(Evaluate());
    Check(config.Roots == 2);
});

Test("SSD suppression retains only the affected layer on an output", () =>
{
    var config = new SuppressionConfig(true);
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var panel = new WaylandLayerSnapshot {
        Id = "panel", OutputName = "screen", Layer = LayerKindSnapshot.Top,
        Position = new() { X = 1, Y = 2, Width = 100, Height = 30 },
        Anchor = new() { Top = true, Left = true, Right = true, Bottom = false },
        ExclusiveZone = new() { Mode = LayerZoneMode.Exclusive, Size = 30 },
        Margin = new() { Left = 0, Top = 0, Right = 0, Bottom = 0 },
        DesiredSize = new() { Width = 0, Height = 30 }, KeyboardInteractivity = default,
    };
    var request = new LayerEffectsRequest("screen", [panel, panel with { Id = "other" }]);
    var first = session.LayerEffects(request).Assignments;
    session.InvokeKeyBinding(new("hold"));
    Check(session.InvokeKeyBinding(new("write")).Updates is { DirtyLayerIds: ["other"] });
    var held = session.LayerEffects(request).Assignments;
    float? Amount(WireSurfaceEffect item) => item.Effects!.Behind!.Effect.Pipeline.Single().Amount;
    Check(Amount(first[0]) == 0 && Amount(held[0]) == 0 && Amount(held[1]) == 1);
    Check(session.InvokeKeyBinding(new("release")).Updates is { DirtyLayerIds: ["panel"] });
    Check(Amount(session.LayerEffects(request).Assignments[0]) == 1);
    session.InvokeKeyBinding(new("hold"));
    session.InvokeKeyBinding(new("write"));
    session.LayerEffects(new("screen", []));
    Check(session.InvokeKeyBinding(new("release")).Updates is null);
    Check(Amount(session.LayerEffects(request).Assignments[0]) == 2);
});

Test("SSD policies distinguish structural, node, effect and unscoped writes", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<int> shared, effect, unscoped;
    using (var call = updates.Begin()) {
        shared = updates.Create(0);
        effect = updates.Create(0);
        unscoped = updates.Create(0);
        updates.BeginRender();
        _ = shared.Value;
        var effects = new RuntimeUpdates.ReadSet();
        updates.Capture(effects, () => effect.Value);
        updates.EndRender("a", new(), null, effects);
        updates.BeginRender();
        var nodes = new RuntimeUpdates.ReadSet();
        nodes.Visit("root.Label");
        updates.Capture(nodes, () => shared.Value);
        updates.EndRender("b", nodes, null);
        updates.BeginRender();
        _ = shared.Value;
        updates.EndLayerRender("a");
        call.Complete();
    }
    WireUpdates? Change(SsdRebuildOptions options, Action update)
    {
        using var call = updates.Begin();
        using (updates.SuppressSsdRebuild(options)) update();
        return call.Complete();
    }
    Check(Change(new(), () => shared.Value++) is {
        DirtyWindowIds: ["a", "b"], DirtyLayerIds: ["a"], WindowScopes: [{ NodeIds: ["root.Label"] }]
    });
    Check(Change(new() { OnViolation = SsdRebuildPolicy.Warn }, () => shared.Value++) is null);
    Check(Change(new() { OnViolation = SsdRebuildPolicy.SuppressUnsafe, WindowIds = ["a"], LayerIds = [] },
        () => shared.Value++) is { DirtyWindowIds: ["b"], DirtyLayerIds: ["a"] });
    var strict = new SsdRebuildOptions { OnViolation = SsdRebuildPolicy.Throw };
    var value = shared.Peek();
    Check(Failure(() => Change(strict, () => shared.Value++)).Contains("SSD rebuild"));
    Check(shared.Peek() == value);
    Check(Change(strict, () => effect.Value++) is { DirtyWindowIds: ["a"] });
    Check(Change(strict with { AllowManagedWindowOnly = false }, () => shared.Value++) is { DirtyWindowIds: ["a", "b"] });
    Check(Failure(() => Change(strict, () => unscoped.Value++)).Contains("unknown-signal"));
    Check(Change(strict with { WindowIds = ["a"] }, () => unscoped.Value++) is {
        DirtyWindowIds: ["a", "b"], DirtyLayerIds: ["a"]
    });
    Check(Change(new() { OnViolation = SsdRebuildPolicy.FallbackLast }, () => unscoped.Value++) is {
        DirtyWindowIds: ["a", "b"], DirtyLayerIds: ["a"]
    });
});

Test("untracked signal writes refresh all known windows and layers", () =>
{
    var updates = new RuntimeUpdates();
    var panel = new WaylandLayerSnapshot {
        Id = "panel", OutputName = "screen", Layer = LayerKindSnapshot.Top,
        Position = new() { X = 1, Y = 2, Width = 100, Height = 30 },
        Anchor = new() { Top = true, Left = true, Right = true, Bottom = false },
        ExclusiveZone = new() { Mode = LayerZoneMode.Exclusive, Size = 30 },
        Margin = new() { Left = 0, Top = 0, Right = 0, Bottom = 0 },
        DesiredSize = new() { Width = 0, Height = 30 }, KeyboardInteractivity = default,
    };
    ISignal<int> source;
    using (var call = updates.Begin()) {
        source = updates.Create(0);
        updates.ObserveSignals(snapshot);
        updates.ObserveSignals(Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", "\"id\": \"2\"")));
        updates.SyncLayers([panel, panel with { Id = "other", OutputName = "second" }]);
        call.Complete();
    }

    void CheckFullRefresh(WireUpdates? result) =>
        Check(result is { RuntimeDirty: true, DirtyWindowIds: ["1", "2"], DirtyLayerIds: ["other", "panel"], WindowScopes: [] });

    using (var call = updates.Begin()) {
        source.Value = 1;
        CheckFullRefresh(call.Complete());
    }
    using (var call = updates.Begin()) {
        source.Value = 1;
        Check(call.Complete() is null);
    }

    var fallbackLast = new SsdRebuildOptions { OnViolation = SsdRebuildPolicy.FallbackLast };
    IDisposable disabled;
    using (var call = updates.Begin()) {
        disabled = updates.SuppressSsdRebuild(fallbackLast with { AllowManagedWindowOnly = false });
        source.Value = 2;
        CheckFullRefresh(call.Complete());
    }
    using (var call = updates.Begin()) {
        disabled.Dispose();
        Check(call.Complete() is null);
    }

    IDisposable held;
    using (var call = updates.Begin()) {
        held = updates.SuppressSsdRebuild(fallbackLast);
        source.Value = 3;
        Check(call.Complete() is null);
    }
    using (var call = updates.Begin()) {
        held.Dispose();
        CheckFullRefresh(call.Complete());
    }
});

Test("unknown signal diagnostics count writes and report each source and call site once", () =>
{
    const string debugVariable = "SHOJI_SIGNAL_UNKNOWN_DEBUG";
    const string framesVariable = "SHOJI_SIGNAL_UNKNOWN_DEBUG_FRAMES";
    var previousDebug = Environment.GetEnvironmentVariable(debugVariable);
    var previousFrames = Environment.GetEnvironmentVariable(framesVariable);
    var previousError = Console.Error;
    using var error = new StringWriter();
    try {
        Console.SetError(error);
        Environment.SetEnvironmentVariable(debugVariable, "1");
        Environment.SetEnvironmentVariable(framesVariable, "1");
        var updates = new RuntimeUpdates();
        using (var call = updates.Begin()) {
            var first = updates.Create(0);
            var second = updates.Create(0);
            WriteFirst(first);
            WriteFirst(first);
            var beforeSuppressedWrite = error.ToString();
            using (updates.SuppressSsdRebuild(new() { OnViolation = SsdRebuildPolicy.SuppressUnsafe }))
                WriteSecond(first);
            Check(error.ToString() == beforeSuppressedWrite);
            WriteSecond(first);
            WriteFirst(second);
            call.Complete();
        }
        var lines = ErrorLines();
        Check(lines.Length == 6, error.ToString());
        CheckWarning(lines[0], 1, 1);
        Check(lines[1].Contains(nameof(WriteFirst), StringComparison.Ordinal));
        CheckWarning(lines[2], 1, 3);
        Check(lines[3].Contains(nameof(WriteSecond), StringComparison.Ordinal));
        CheckWarning(lines[4], 2, 1);
        Check(lines[5].Contains(nameof(WriteFirst), StringComparison.Ordinal));

        error.GetStringBuilder().Clear();
        Environment.SetEnvironmentVariable(framesVariable, "2");
        WriteWithNewRuntime();
        lines = ErrorLines();
        Check(lines.Length == 3, error.ToString());
        CheckWarning(lines[0], 1, 1);
        Check(lines[1].Contains(nameof(WriteFirst), StringComparison.Ordinal));
        Check(lines[2].Contains(nameof(WriteWithNewRuntime), StringComparison.Ordinal));

        error.GetStringBuilder().Clear();
        Environment.SetEnvironmentVariable(debugVariable, "0");
        WriteWithNewRuntime();
        Check(error.ToString().Length == 0);
    } finally {
        Console.SetError(previousError);
        Environment.SetEnvironmentVariable(debugVariable, previousDebug);
        Environment.SetEnvironmentVariable(framesVariable, previousFrames);
    }

    string[] ErrorLines() =>
        error.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    void CheckWarning(string line, int id, int count) =>
        Check(line == $"[shoji_wm/unknown-signal] signal#{id} written without scoped dependency (count={count}); top frames:");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteFirst(ISignal<int> source) => source.Value++;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteSecond(ISignal<int> source) => source.Update(value => value + 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteWithNewRuntime()
    {
        var updates = new RuntimeUpdates();
        using var call = updates.Begin();
        WriteFirst(updates.Create(0));
        call.Complete();
    }
});

Test("SSD suppression respects stack order, copied filters and target destruction", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var source = updates.Create(0);
    foreach (var id in new[] { "one", "two" }) {
        updates.BeginRender();
        _ = source.Value;
        updates.EndRender(id);
    }
    var ids = new[] { "one" };
    var outer = updates.SuppressSsdRebuild(new() { OnViolation = SsdRebuildPolicy.Throw });
    var inner = updates.SuppressSsdRebuild(new() { OnViolation = SsdRebuildPolicy.FallbackLast, WindowIds = ids });
    ids[0] = "two";
    source.Value++;
    outer.Dispose();
    source.Value++;
    updates.ForgetWindow("one");
    inner.Dispose();
    Check(call.Complete() is { DirtyWindowIds: ["two"] });
    Check(updates.Committed.Signals.Suppressions.IsEmpty && updates.Committed.Signals.Held.IsEmpty);
});

Test("SSD suppression diagnostics report nested scopes and delayed targets", () =>
{
    const string debugVariable = "SHOJI_SSD_SUPPRESSION_DEBUG";
    const string prefix = "ssd-suppression ";
    var previousDebug = Environment.GetEnvironmentVariable(debugVariable);
    var previousOutput = Console.Out;
    using var output = new StringWriter();
    string enabledLog;
    try {
        Console.SetOut(output);
        Environment.SetEnvironmentVariable(debugVariable, "0");
        ExerciseSuppression();
        enabledLog = output.ToString();

        output.GetStringBuilder().Clear();
        Environment.SetEnvironmentVariable(debugVariable, null);
        ExerciseSuppression();
        Check(output.ToString().Length == 0);
    } finally {
        Console.SetOut(previousOutput);
        Environment.SetEnvironmentVariable(debugVariable, previousDebug);
    }

    var events = enabledLog.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => {
            Check(line.StartsWith(prefix, StringComparison.Ordinal), line);
            var jsonStart = line.IndexOf(' ', prefix.Length);
            Check(jsonStart > prefix.Length, line);
            return (Name: line[prefix.Length..jsonStart], Details: Parse<JsonElement>(line[(jsonStart + 1)..]));
        }).ToArray();
    Check(events.Select(item => item.Name).SequenceEqual([
        "runtime-suppress-begin", "runtime-suppress-begin", "runtime-suppress-delay", "runtime-suppress-not-applicable",
        "runtime-suppress-release", "runtime-suppress-flush-targets", "runtime-suppress-release",
    ]), enabledLog);

    var outer = events[0].Details;
    var inner = events[1].Details;
    var outerId = outer.GetProperty("id").GetUInt64();
    var innerId = inner.GetProperty("id").GetUInt64();
    Check(outerId != innerId && outer.GetProperty("stackDepth").GetInt32() == 1);
    Check(inner.GetProperty("stackDepth").GetInt32() == 2 && inner.GetProperty("allowManagedWindowOnly").GetBoolean());
    Check(inner.GetProperty("onViolation").GetString() == "fallback-last");
    Check(Ids(inner, "windowIds") is ["one"] && Ids(inner, "layerIds") is ["panel"]);
    Check(Ids(inner, "delayedDirtyWindows").Length == 0 && Ids(inner, "delayedDirtyLayers").Length == 0);

    var delay = events[2].Details;
    Check(delay.GetProperty("scope").GetString() == "window-structure" && delay.GetProperty("id").GetString() == "one");
    var skipped = events[3].Details;
    Check(skipped.GetProperty("scope").GetString() == "layer-structure" && skipped.GetProperty("id").GetString() == "other");
    foreach (var state in new[] { delay.GetProperty("suppression"), skipped.GetProperty("suppression") }) {
        Check(state.GetProperty("id").GetUInt64() == innerId && state.GetProperty("stackDepth").GetInt32() == 2);
        Check(Ids(state, "delayedDirtyWindows") is ["one"] && Ids(state, "delayedDirtyLayers").Length == 0);
    }
    foreach (var state in new[] { events[4].Details, events[5].Details }) {
        Check(state.GetProperty("id").GetUInt64() == innerId && state.GetProperty("stackDepth").GetInt32() == 1);
        Check(Ids(state, "delayedDirtyWindows") is ["one"] && !state.GetProperty("delayedRuntimeDirty").GetBoolean());
    }
    var last = events[6].Details;
    Check(last.GetProperty("id").GetUInt64() == outerId && last.GetProperty("stackDepth").GetInt32() == 0);

    static string?[] Ids(JsonElement state, string property) =>
        state.GetProperty(property).EnumerateArray().Select(id => id.GetString()).ToArray();

    void ExerciseSuppression()
    {
        var updates = new RuntimeUpdates();
        using var call = updates.Begin();
        var window = updates.Create(0);
        var layer = updates.Create(0);
        updates.BeginRender();
        _ = window.Value;
        updates.EndRender("one");
        updates.BeginRender();
        _ = layer.Value;
        updates.EndLayerRender("other");
        using (updates.SuppressSsdRebuild())
        using (updates.SuppressSsdRebuild(new() {
            OnViolation = SsdRebuildPolicy.FallbackLast, WindowIds = ["one"], LayerIds = ["panel"],
        })) {
            window.Value++;
            layer.Value++;
        }
        Check(call.Complete() is { DirtyWindowIds: ["one"], DirtyLayerIds: ["other"] });
    }
});

Test("SSD diagnostics trace initial preview, first render and cached snapshot reuse", () =>
{
    const string debugVariable = "SHOJI_SSD_SUPPRESSION_DEBUG";
    const string prefix = "ssd-suppression ";
    var previousDebug = Environment.GetEnvironmentVariable(debugVariable);
    var previousOutput = Console.Out;
    using var output = new StringWriter();
    var updatedSnapshot = Parse<WaylandWindowSnapshot>(Json(snapshot).Replace("Kitty", "Dock"));
    string candidateOutput;
    try {
        Environment.SetEnvironmentVariable(debugVariable, "1");
        Console.SetOut(output);
        using var session = new RuntimeSession(new PlacementConfig(false));
        session.LifecycleEnable(new("initial"));
        Check(session.EvaluateCandidatePreview(CandidatePreview()) is { TreeId: 0, ManagedWindow.Rect.X: 10 });
        candidateOutput = output.ToString();
        Check(session.EvaluatePreview(Preview()) is { TreeId: 0, ManagedWindow.Rect.X: 10 });
        var first = session.Evaluate(Evaluate());
        var cached = session.EvaluateCached(Cached() with { Snapshot = updatedSnapshot, TreeId = first.TreeId });
        Check(first.TreeId != 0 && cached.ReuseTree && cached.TreeId == first.TreeId);
        Check(session.EvaluatePreview(Preview()) is { TreeId: 0, ManagedWindow.Rect.X: 10 });
    } finally {
        Console.SetOut(previousOutput);
        Environment.SetEnvironmentVariable(debugVariable, previousDebug);
    }

    string[] expected = [
        "runtime-preconfigure-new-cache",
        "runtime-emit-open",
        "runtime-emit-initial-configure",
        "runtime-preconfigure-reevaluate",
        "runtime-preconfigure-result",
        "runtime-evaluate-preconfigured-to-render",
        "runtime-emit-first-commit",
        "runtime-evaluate-existing-dirty",
        "runtime-evaluate-cached-update-snapshot",
        "runtime-evaluate-existing-clean",
    ];
    Check(!expected.Any(name => candidateOutput.Contains($"{prefix}{name} ", StringComparison.Ordinal)), candidateOutput);
    var events = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
        .Select(line => line[prefix.Length..].Split(' ', 2))
        .Where(parts => expected.Contains(parts[0], StringComparer.Ordinal))
        .Select(parts => (Name: parts[0], Details: Parse<JsonElement>(parts[1])))
        .ToArray();
    Check(events.Select(item => item.Name).SequenceEqual(expected), output.ToString());
    foreach (var index in new[] { 1, 2, 3, 4, 6, 7, 8, 9 })
        Check(events[index].Details.GetProperty("windowId").GetString() == snapshot.Id);

    var initial = events[0].Details.GetProperty("snapshot");
    Check(initial.GetProperty("windowId").GetString() == snapshot.Id && initial.GetProperty("title").GetString() == snapshot.Title);
    Check(events[1].Details.GetProperty("phase").GetString() == "preconfigure-new-cache");
    Check(events[2].Details.GetProperty("phase").GetString() == "preconfigure-new-cache");
    Check(events[3].Details.GetProperty("phase").GetString() == "new-cache");
    Check(events[3].Details.GetProperty("dirtyNodeIds").GetArrayLength() == 0);
    Check(events[4].Details.GetProperty("managedWindow").GetProperty("rect").GetProperty("x").GetDouble() == 10);

    var firstRender = events[5].Details;
    Check(firstRender.GetProperty("nowMs").GetUInt64() == context.NowMs);
    Check(firstRender.GetProperty("snapshot").GetProperty("windowId").GetString() == snapshot.Id);
    Check(events[6].Details.GetProperty("phase").GetString() == "evaluate-existing");
    Check(events[6].Details.GetProperty("wasPreconfigured").GetBoolean());
    Check(events[7].Details.GetProperty("wasPreconfigured").GetBoolean());
    Check(events[7].Details.GetProperty("dirtyNodeIds").GetArrayLength() == 0);

    Check(events[8].Details.GetProperty("snapshot").GetProperty("title").GetString() == updatedSnapshot.Title);
    Check(!events[9].Details.GetProperty("wasPreconfigured").GetBoolean());
    Check(!events[9].Details.GetProperty("updated").GetBoolean());
});

Test("scoped SSD suppression releases after synchronous and asynchronous callbacks", () =>
{
    var updates = new RuntimeUpdates();
    IRuntimeController runtime = updates;
    var options = new SsdRebuildOptions { OnViolation = SsdRebuildPolicy.FallbackLast, WindowIds = ["one"] };
    ISignal<int> source;
    using (var call = updates.Begin()) {
        source = updates.Create(0);
        updates.BeginRender();
        _ = source.Value;
        updates.EndRender("one");
        call.Complete();
    }

    void WriteWhileHeld()
    {
        source.Value++;
        Check(updates.HoldingTree("one"));
    }

    void VerifyRelease(Action invoke)
    {
        using var call = updates.Begin();
        invoke();
        Check(!updates.HoldingTree("one"));
        Check(call.Complete() is { DirtyWindowIds: ["one"] });
        Check(updates.Committed.Signals.Suppressions.IsEmpty && updates.Committed.Signals.Held.IsEmpty);
    }

    const string failure = "callback failed";
    VerifyRelease(() => runtime.WithSsdRebuildSuppressed(options, WriteWhileHeld));
    VerifyRelease(() => Check(runtime.WithSsdRebuildSuppressed(options, () => {
        WriteWhileHeld();
        return 42;
    }) == 42));
    Action fail = () => {
        WriteWhileHeld();
        throw new InvalidOperationException(failure);
    };
    VerifyRelease(() => Check(Failure(() => runtime.WithSsdRebuildSuppressed(options, fail)) == failure));

    VerifyRelease(() => HookContext.Invoke<int>(async _ => {
        Task pending = runtime.WithSsdRebuildSuppressed(options, async () => {
            await Task.Yield();
            WriteWhileHeld();
        });
        Check(!pending.IsCompleted);
        WriteWhileHeld();
        await pending;
    }, 0));

    void InvokeAsyncResult(bool shouldFail) => HookContext.Invoke<int>(async _ => {
        Task<int> pending = runtime.WithSsdRebuildSuppressed(options, async () => {
            await Task.Yield();
            WriteWhileHeld();
            if (shouldFail) throw new InvalidOperationException(failure);
            return 42;
        });
        Check(!pending.IsCompleted);
        WriteWhileHeld();
        Check(await pending == 42);
    }, 0);

    VerifyRelease(() => {
        var canceled = runtime.WithSsdRebuildSuppressed(options, () => {
            WriteWhileHeld();
            return Task.FromCanceled(new CancellationToken(canceled: true));
        });
        Check(canceled.IsCanceled);
    });
    VerifyRelease(() => InvokeAsyncResult(false));
    VerifyRelease(() => Check(Failure(() => InvokeAsyncResult(true)) == failure));

    async ValueTask WriteValueTask()
    {
        await Task.Yield();
        WriteWhileHeld();
    }

    async ValueTask<int> WriteValueTaskResult()
    {
        await WriteValueTask();
        return 42;
    }

    VerifyRelease(() => HookContext.Invoke<int>(async _ => {
        ValueTask pending = runtime.WithSsdRebuildSuppressed(options, WriteValueTask);
        Check(!pending.IsCompleted);
        WriteWhileHeld();
        await pending;
    }, 0));
    VerifyRelease(() => HookContext.Invoke<int>(async _ => {
        ValueTask<int> pending = runtime.WithSsdRebuildSuppressed(options, WriteValueTaskResult);
        Check(!pending.IsCompleted);
        WriteWhileHeld();
        Check(await pending == 42);
    }, 0));

    VerifyRelease(() => Check(Failure(() => HookContext.Invoke<int>(async _ => {
        var completion = new TaskCompletionSource();
        ValueTask pending = runtime.WithSsdRebuildSuppressed(options, () => new ValueTask(completion.Task));
        Check(!pending.IsCompleted);
        WriteWhileHeld();
        completion.SetException(new InvalidOperationException(failure));
        await pending;
    }, 0)) == failure));
    VerifyRelease(() => Check(Failure(() => HookContext.Invoke<int>(async _ => {
        var completion = new TaskCompletionSource<int>();
        ValueTask<int> pending = runtime.WithSsdRebuildSuppressed(options, () => new ValueTask<int>(completion.Task));
        Check(!pending.IsCompleted);
        WriteWhileHeld();
        completion.SetException(new InvalidOperationException(failure));
        await pending;
    }, 0)) == failure));
});

Test("window dependencies retain overlapping decoration, placement and effect reads", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var root = updates.Create(1);
    var node = updates.Create(2);
    var effect = updates.Create(3);
    updates.BeginRender();
    _ = root.Value;
    var tree = new RuntimeUpdates.ReadSet();
    tree.Visit("root.Label");
    updates.Capture(tree, () => root.Value + node.Value);
    var placement = new RuntimeUpdates.ReadSet();
    updates.Capture(placement, () => root.Value + node.Value);
    var effects = new RuntimeUpdates.ReadSet();
    updates.Capture(effects, () => effect.Value + node.Value);
    updates.EndRender("1", tree, placement, effects);
    node.Value++;
    Check(call.Complete() is { DirtyWindowIds: ["1"], WindowScopes: [] });
    var graph = updates.Committed.Signals;
    Check(graph.ScopeFor(new("1"), root) is { Decoration: true, Placement: true, Effect: false, Nodes: null });
    Check(graph.ScopeFor(new("1"), node) is { Decoration: true, Placement: true, Effect: true, Nodes: ["root.Label"] });
    Check(graph.ScopeFor(new("1"), effect) is { Decoration: false, Placement: false, Effect: true });
});

Test("node notifications preserve full reads, merge placement and roll back changed paths", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<int> text, opacity;
    using (var call = updates.Begin()) {
        text = updates.Create(0);
        opacity = updates.Create(0);
        call.Complete();
    }
    void Render(string path, bool root = false, bool shared = false) {
        updates.BeginRender();
        if (root) _ = text.Value;
        var nodes = new RuntimeUpdates.ReadSet();
        nodes.Visit(path);
        updates.Capture(nodes, () => text.Value);
        var managed = new RuntimeUpdates.ReadSet();
        updates.Capture(managed, () => opacity.Value + (shared ? text.Value : 0));
        updates.EndRender("1", nodes, managed);
    }
    WireUpdates Change(bool both = false) {
        using var call = updates.Begin();
        text.Value++;
        if (both) opacity.Value++;
        return call.Complete()!;
    }
    using (var call = updates.Begin()) {
        Render("root.Label#title");
        call.Complete();
    }
    using (updates.Begin()) Render("root.Label#discarded");
    Check(Change().WindowScopes is [{ WindowId: "1", NodeIds: ["root.Label#title"] }]);
    Check(Change(both: true) is { DirtyWindowIds: ["1"], WindowScopes: [] });
    foreach (var root in new[] { false, true }) {
        using (var call = updates.Begin()) {
            Render("root", root, shared: !root);
            call.Complete();
        }
        Check(Change() is { DirtyWindowIds: ["1"], WindowScopes: [] });
    }
    using (var call = updates.Begin()) {
        updates.ForgetWindow("1");
        call.Complete();
    }
    Check(updates.Committed.Signals.Scopes.IsEmpty);
});

Test("layer and window signals use independent IDs and roll back failed renders", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<int> source;
    using (var call = updates.Begin()) {
        source = updates.Create(0);
        updates.BeginRender();
        _ = source.Value;
        updates.EndRender("shared");
        updates.BeginRender();
        _ = source.Value;
        updates.EndLayerRender("shared");
        call.Complete();
    }
    using (updates.Begin()) {
        updates.BeginRender();
        updates.EndLayerRender("shared");
    }
    using (var call = updates.Begin()) {
        source.Value++;
        var result = call.Complete()!;
        Check(result.DirtyWindowIds.SequenceEqual(["shared"]) && result.DirtyLayerIds.SequenceEqual(["shared"]));
    }
    using (var call = updates.Begin()) {
        source.Value++;
        updates.ForgetWindow("shared");
        var result = call.Complete()!;
        Check(result.DirtyWindowIds.Count == 0 && result.DirtyLayerIds.SequenceEqual(["shared"]));
    }
    using (var call = updates.Begin()) {
        updates.BeginRender();
        _ = source.Peek();
        updates.EndLayerRender("shared");
        source.Value++;
        Check(call.Complete() is { RuntimeDirty: true, DirtyWindowIds: [], DirtyLayerIds: [] });
    }
});

Test("live window signals survive equivalent snapshots, previews and failed publication", () =>
{
    var config = new LiveWindowConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var signals = config.Live!;
    Check(signals.Title is not ISignal<string>);
    var cached = Cached() with { TreeId = first.TreeId };
    Check(session.EvaluateCached(cached with { Snapshot = Parse<WaylandWindowSnapshot>(Json(snapshot)) }).ReuseTree);
    var changed = Parse<WaylandWindowSnapshot>(Json(snapshot).Replace("Kitty", "Next"));
    Check(session.EvaluatePreview(Preview(changed)).Node.Props.Text == changed.Title);
    Check(signals.Title.Value == snapshot.Title);
    Check(Failure(() => session.Publish<EvaluateCachedRequest, int>(snapshot.Id,
        cached with { Snapshot = changed }, static (s, r) => {
            s.EvaluateCached(r);
            throw new InvalidOperationException("rejected");
        })) == "rejected");
    Check(signals.Title.Peek() == snapshot.Title && session.EvaluateCached(cached).ReuseTree);
    var result = session.EvaluateCached(cached with { Snapshot = changed });
    Check(!result.ReuseTree && result.Node.Props.Text == changed.Title && config.Roots == 1);
    Check(signals.Title.Peek() == changed.Title && result.Updates?.DirtyWindowIds.Count is null or 0);
    session.WindowClosed(new(snapshot.Id));
    session.Evaluate(Evaluate());
    Check(config.Roots == 2 && !ReferenceEquals(config.Live, signals));
});

Test("live window position tracks individual coordinates across cached evaluation", () =>
{
    var config = new LivePositionConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var retained = config.Opened!.Position;
    Check(retained is { X: 0.5, Y: 0, Width: 800, Height: 600 });
    Check(first.Node.Props.Text == "800" && config.Renders == 1);

    var json = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
    var position = json["position"]!;
    EvaluateCachedRequest CachedAt(ulong treeId) =>
        Cached() with { TreeId = treeId, Snapshot = Parse<WaylandWindowSnapshot>(json.ToJsonString()) };

    position["x"] = 42;
    Check(session.EvaluateCached(CachedAt(first.TreeId)).ReuseTree && config.Renders == 1);
    Check(retained.X == 42);

    position["width"] = 1024;
    var resized = session.EvaluateCached(CachedAt(first.TreeId));
    Check(!resized.ReuseTree && resized.Node.Props.Text == "1024" && config.Renders == 2);
    Check(retained.Width == 1024);

    position["y"] = 24;
    position["height"] = 720;
    Check(session.EvaluateCached(CachedAt(resized.TreeId)).ReuseTree && config.Renders == 2);
    Check(retained is { X: 42, Y: 24, Width: 1024, Height: 720 });
});

Test("retained windows expose current properties while snapshots and rejected renders stay isolated", () =>
{
    var changedJson = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
    changedJson["title"] = "Updated";
    changedJson["appId"] = "other";
    changedJson["isFocused"] = false;
    changedJson["isFloating"] = false;
    changedJson["isMaximized"] = true;
    changedJson["isFullscreen"] = true;
    changedJson["isXwayland"] = true;
    changedJson["isTransient"] = true;
    changedJson["isResizable"] = false;
    changedJson["parentId"] = "parent";
    changedJson["sizeConstraints"] = System.Text.Json.Nodes.JsonNode.Parse("""{"min":{"width":320,"height":200},"max":null}""");
    changedJson["decoration"]!["protocol"] = "xwayland";
    changedJson["decoration"]!["mode"] = "client";
    changedJson["icon"] = System.Text.Json.Nodes.JsonNode.Parse("""{"name":"other","bytes":[1,2]}""");
    changedJson["interaction"]!["hoveredIds"]!.AsArray().Add("close");
    var changed = Parse<WaylandWindowSnapshot>(changedJson.ToJsonString());

    var config = new DirectWindowPropertiesConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var retained = config.Opened!;
    CheckProperties(snapshot);
    var result = session.EvaluateCached(Cached() with { Snapshot = changed, TreeId = first.TreeId });
    Check(!result.ReuseTree && result.Node.Props.Text == "Updated:False" && config.Renders == 2);
    CheckProperties(changed);

    var cached = Cached() with { Snapshot = changed, TreeId = result.TreeId };
    Check(Failure(() => session.Publish<EvaluateCachedRequest, int>(snapshot.Id, cached with { Snapshot = snapshot }, (s, r) => {
        Check(s.EvaluateCached(r).Node.Props.Text == $"{snapshot.Title}:True");
        CheckProperties(snapshot);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    CheckProperties(changed);
    Check(session.EvaluateCached(cached) is { ReuseTree: true, Node.Props.Text: "Updated:False" });
    Check(config.Renders == 3);

    void CheckProperties(WaylandWindowSnapshot expected)
    {
        Check(ReferenceEquals(retained.Snapshot, snapshot));
        Check(retained.Title == expected.Title && retained.AppId == expected.AppId);
        Check(retained.IsFocused == expected.IsFocused && retained.IsFloating == expected.IsFloating);
        Check(retained.IsMaximized == expected.IsMaximized && retained.IsFullscreen == expected.IsFullscreen);
        Check(retained.IsXwayland == expected.IsXwayland && retained.IsTransient == expected.IsTransient);
        Check(retained.IsResizable == expected.IsResizable && retained.ParentId == expected.ParentId);
        Check(retained.SizeConstraints == expected.SizeConstraints && retained.Decoration == expected.Decoration);
        Check((retained.Icon is null) == (expected.Icon is null) && retained.Icon?.Name == expected.Icon?.Name);
        Check((retained.Icon?.Bytes ?? []).SequenceEqual(expected.Icon?.Bytes ?? []));
        Check(retained.Interaction.HoveredIds.SequenceEqual(expected.Interaction.HoveredIds));
    }
});

Test("window signal effects ignore equal icon and interaction contents and detach on close", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var json = System.Text.Json.Nodes.JsonNode.Parse(fixture)!;
    json["icon"] = System.Text.Json.Nodes.JsonNode.Parse("{\"name\":\"app\",\"bytes\":[1,2]}");
    WaylandWindowSnapshot Read() => Parse<WaylandWindowSnapshot>(json.ToJsonString());
    var live = updates.ObserveSignals(Read());
    updates.BeginRender();
    _ = live.Title.Value;
    updates.EndLayerRender("panel");
    updates.BeginRender();
    _ = live.Title.Value;
    _ = live.IsFocused.Value;
    updates.EndRender("other");
    var xChanges = 0;
    updates.Effect(() => { _ = live.PositionX.Value; xChanges++; });
    var runs = 0;
    updates.Effect(() => {
        _ = live.Interaction.Value;
        _ = live.Icon.Value;
        _ = live.SizeConstraints.Value;
        _ = live.Decoration.Value;
        _ = (live.Position.X, live.Position.Width);
        runs++;
    });
    updates.ObserveSignals(Read());
    Check(runs == 1);
    json["icon"]!["bytes"]![1] = 3;
    updates.ObserveSignals(Read());
    json["interaction"]!["hoveredIds"]!.AsArray().Add("close");
    updates.ObserveSignals(Read());
    Check(runs == 3);
    json["position"]!["width"] = 1600;
    updates.ObserveSignals(Read());
    Check(runs == 4 && xChanges == 1 && live.PositionWidth.Value == 1600);
    json["position"]!["x"] = 42;
    updates.ObserveSignals(Read());
    Check(runs == 5 && xChanges == 2 && live.PositionX.Value == 42);
    updates.ForgetWindow(snapshot.Id);
    call.Complete();
    var graph = updates.Committed.Signals;
    Check(graph.Reads.IsEmpty && graph.Readers.IsEmpty);
    Check(graph.Windows.IsEmpty && graph.Effects.IsEmpty && graph.Values.IsEmpty && graph.Listeners.IsEmpty);
});

Test("decoration negotiation isolates live signals, actions and lifecycle across ID reuse", () =>
{
    var config = new NegotiationConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var request = new DecorationPolicyRequest(snapshot, new() {
        CanNegotiate = true, Protocol = WindowDecorationProtocolSnapshot.XdgDecorationV1,
        Reason = WindowDecorationPolicyReasonSnapshot.ClientRequest, ClientPreference = WindowDecorationModeSnapshot.Client,
    });
    Check(session.DecorationPolicy(request).Mode == WindowDecorationModeSnapshot.Client);
    var retained = config.Policy!;
    Check(config.Count == 1 && config.Events.Count == 0);
    var changed = Parse<WaylandWindowSnapshot>(fixture.Replace("Kitty", "Updated"));
    session.DecorationPolicy(request with { Snapshot = changed });
    Check(config.Count == 2 && retained.Title.Value == changed.Title && config.Events.Count == 0);
    session.WindowClosed(new(snapshot.Id));
    Check(config.Events.Count == 0);
    session.DecorationPolicy(request);
    Check(config.Count == 1 && retained != config.Policy);
    Check(session.Evaluate(Evaluate()).Node.Props.Text == "0");
    Check(config.Events.SequenceEqual(["open", "commit"]));
    config.TryClose = true;
    Check(Failure(() => session.DecorationPolicy(request)).Contains("Window actions"));
    config.TryClose = false;
    Check(Failure(() => session.InvokeKeyBinding(new("reject"))).Contains("rejected"));
    Check(session.DecorationPolicy(request).Mode == WindowDecorationModeSnapshot.Client && config.Count == 2);
    session.InvokeKeyBinding(new("replace"));
    Check(session.DecorationPolicy(request).Mode == WindowDecorationModeSnapshot.Server);
    session.WindowClosed(new(snapshot.Id));
    Check(config.Events.SequenceEqual(["open", "commit", "close"]));
});

Test("toplevel opaque regions update independently of cached decorations and clear to default", () =>
{
    var config = new SurfacePolicyConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    Check(first.ManagedWindow is null);
    var cached = Cached() with { TreeId = first.TreeId };
    Check(session.InvokeKeyBinding(new("ignore")).Updates!.WindowScopes is [{ NodeIds: [] }]);
    var changed = session.EvaluateCached(cached);
    Check(changed.ReuseTree && config.Roots == 1);
    Check(changed.ManagedWindow is { Managed: false, OpaqueRegion: OpaqueRegionPolicy.Ignore });
    Check(session.EvaluatePreview(Preview()).ManagedWindow is { Managed: true, OpaqueRegion: OpaqueRegionPolicy.Trust });
    Check(session.InvokeKeyBinding(new("clear")).Updates!.WindowScopes is [{ NodeIds: [] }]);
    var cleared = session.EvaluateCached(cached);
    Check(cleared.ReuseTree && cleared.ManagedWindow is null && config.Roots == 2);
    session.WindowClosed(new(snapshot.Id));
    Check(session.InvokeKeyBinding(new("ignore")).Updates?.WindowScopes.Count is null or 0);
});

Test("window transforms survive cached renders, isolate preview, roll back and expire", () =>
{
    var config = new TransformConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    Check(first.ManagedWindow is { Managed: false, Transform.TranslateX: 12 });
    var cached = Cached() with { TreeId = first.TreeId };
    Check(session.EvaluatePreview(Preview()).ManagedWindow!.Transform.TranslateX == 42);
    Check(Failure(() => session.InvokeKeyBinding(new("fail"))).Contains("rejected"));
    var after = session.EvaluateCached(cached);
    Check(after.ReuseTree && after.ManagedWindow!.Transform.TranslateX == 12);
    Check(session.InvokeKeyBinding(new("move")).Updates!.WindowScopes is [{ NodeIds: [] }]);
    var moved = session.EvaluateCached(cached);
    Check(moved.ReuseTree && moved.ManagedWindow!.Transform.TranslateX == 24);
    session.WindowClosed(new(snapshot.Id));
    Check(Failure(() => session.InvokeKeyBinding(new("move"))).Contains("disposed"));
    Check(session.Evaluate(Evaluate()).ManagedWindow!.Transform.TranslateX == 12);
});

Test("managed transform fields track cached placement and roll back failed updates", () =>
{
    var config = new BoundTransformConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    Check(first.ManagedWindow!.Transform is { Origin: { X: .5, Y: .25 }, TranslateX: 8, TranslateY: -2,
        ScaleX: .5, ScaleY: 1, Opacity: .75f });
    var cached = Cached() with { TreeId = first.TreeId };
    Check(Failure(() => session.InvokeKeyBinding(new("fail"))).Contains("rejected"));
    Check(session.EvaluateCached(cached).ManagedWindow!.Transform.ScaleX == .5);
    Check(session.InvokeKeyBinding(new("change")).Updates!.WindowScopes is [{ NodeIds: [] }]);
    var after = session.EvaluateCached(cached);
    Check(after.ReuseTree && config.Renders == 1);
    Check(after.ManagedWindow!.Transform is { Origin: { X: 0, Y: .25 }, TranslateX: 8, TranslateY: 0,
        ScaleX: 0, ScaleY: 1, Opacity: .75f });
});

Test("managed transform signals override static axes and snapshot a shared scale once", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var shared = updates.Create(.75);
    var reads = 0;
    var fields = new ManagedWindowTransformSignals {
        Scale = shared.Map(x => { reads++; return x; }),
        Origin = updates.Create(new TransformOrigin { X = .25, Y = .5 }),
        OriginY = shared,
    };
    WireManagedWindow Snapshot(ManagedWindowTransformSignals bindings) => new(new() {
        Transform = new() { Signals = bindings, Scale = 1, TranslateX = -1 },
    }, new() { Signals = new() { OriginX = shared } });
    Check(Snapshot(fields).Transform is { ScaleX: .75, ScaleY: .75, Origin: { X: .25, Y: .75 } });
    Check(reads == 1);
    var overridden = fields with { ScaleX = updates.Create(1d), ScaleY = updates.Create(.5), TranslateX = updates.Create(0d) };
    Check(Snapshot(overridden).Transform is { ScaleX: 1, ScaleY: .5, TranslateX: 0 });
});

Test("managed transforms inherit per axis and respect explicit identity overrides", () =>
{
    var fallback = new WindowTransformSettings {
        Origin = new() { X = 0, Y = 1 }, TranslateX = 9, TranslateY = -4, ScaleX = 2, ScaleY = 3, Opacity = .5,
    };
    var merged = new WireManagedWindow(new() {
        Transform = new() { TranslateX = 0, ScaleY = 1 }, Opacity = 1,
    }, fallback);
    Check(merged is { Managed: true, Transform: { Origin.X: 0, Origin.Y: 1, TranslateX: 0, TranslateY: -4,
        ScaleX: 2, ScaleY: 1, Opacity: 1 } });
    Check(new WireManagedWindow(new() { Transform = new() { Scale = 1, ScaleX = 4 } }, fallback)
        .Transform is { ScaleX: 4, ScaleY: 1, Opacity: .5f });
    Check(new WireManagedWindow(new() { Idle = true }, fallback).Transform.Opacity == 0);
});

Test("window stack order and per-window Z values match upstream edge and relative moves", () =>
{
    var builder = new ConfigurationBuilder();
    var updates = builder.Updates;
    WaylandWindow Window(string id) => new(Parse<WaylandWindowSnapshot>(
        fixture.Replace("\"id\": \"1\"", $"\"id\": \"{id}\"")), _ => { });
    var (a, b, c, d) = (Window("a"), Window("b"), Window("c"), Window("d"));
    using var call = updates.Begin();
    var stack = builder.CreateWindowStack(baseZIndex: 10, step: 3);
    void Order(string ids, params int[] indices) {
        Check(string.Concat(stack.Ids) == ids);
        Check(stack.Windows.Select(w => w.Id).SequenceEqual(stack.Ids));
        Check(stack.Windows.Select(stack.ZIndexValue).SequenceEqual(indices));
        Check(stack.Back == stack.Windows.FirstOrDefault() && stack.Front == stack.Windows.LastOrDefault());
    }
    var index = stack.ZIndex(a);
    Check(index is not ISignal<int> && index.Value == 10 && !stack.Has(a));
    Order("");
    stack.Add(a);
    stack.Add(b);
    stack.Add(c, WindowStackPlacement.Back);
    Order("cab", 7, 10, 13);
    var before = stack.Ids;
    stack.Raise(a);
    stack.Raise(a);
    Order("cba", 7, 13, 16);
    Check(string.Concat(before) == "cab" && index.Value == 16);
    stack.Lower(a);
    Order("acb", 4, 7, 13);
    stack.MoveBefore(b, c);
    Order("abc", 10, 13, 16);
    stack.MoveAfter(a, c);
    Order("bca", 10, 13, 16);
    stack.MoveBefore(b, d);
    Order("cab", 10, 13, 16);
    stack.MoveAfter(c, c);
    Order("abc", 10, 13, 16);
    Check(!stack.Has(d) && stack.Has(a) && ReferenceEquals(index, stack.ZIndex(a)));
    stack.Remove(a);
    Order("bc", 13, 16);
    ThrowsDisposed(() => index.Subscribe(static () => { }));
    var recreated = stack.ZIndex(a);
    var stillStacked = stack.ZIndex(b);
    Check(!ReferenceEquals(index, recreated));
    stack.Clear();
    Order("");
    ThrowsDisposed(() => recreated.Subscribe(static () => { }));
    ThrowsDisposed(() => stillStacked.Subscribe(static () => { }));
    call.Complete();
    Check(updates.Committed.Signals.Stacks.IsEmpty && updates.Committed.Signals.Values.IsEmpty);
});

Test("stack edits roll back, invalidate placement only and release closed handles", () =>
{
    var builder = new ConfigurationBuilder();
    var updates = builder.Updates;
    var a = new WaylandWindow(snapshot, _ => { });
    var b = new WaylandWindow(Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", "\"id\": \"2\"")), _ => { });
    IWindowStack stack;
    IReadOnlySignal<int> index, provisional;
    using (var call = updates.Begin()) {
        stack = builder.CreateWindowStack();
        stack.Add(a);
        stack.Add(b);
        index = stack.ZIndex(a);
        foreach (var window in new[] { a, b }) {
            var root = new ManagedWindow { Signals = new() { ZIndex = stack.ZIndex(window) } };
            var placement = new RuntimeUpdates.ReadSet();
            updates.BeginRender();
            updates.Capture(placement, () => new WireManagedWindow(root));
            updates.EndRender(window.Id, new(), placement);
        }
        call.Complete();
    }
    using (updates.Begin()) {
        stack.Raise(a);
        Check(index.Value == 2);
        stack.Clear();
        ThrowsDisposed(() => index.Subscribe(static () => { }));
        stack.Add(a);
        provisional = stack.ZIndex(a);
        Check(!ReferenceEquals(index, provisional));
        provisional.Subscribe(static () => { });
    }
    Check(stack.Front == b && index.Value == 0);
    using (var call = updates.Begin()) {
        ThrowsDisposed(() => provisional.Subscribe(static () => { }));
        int notifications = 0;
        using (index.Subscribe(() => notifications++))
            stack.Raise(a);
        Check(notifications == 1);
        Check(ReferenceEquals(index, stack.ZIndex(a)));
        Check(call.Complete() is { DirtyWindowIds: ["1"], WindowScopes: [{ WindowId: "1", NodeIds: [] }] });
    }
    updates.ReleaseClosedWindow(a.Id);
    Check(!stack.Has(a) && stack.Front == b);
    using (var call = updates.Begin()) {
        ThrowsDisposed(() => index.Subscribe(static () => { }));
        var closing = stack.ZIndex(b);
        updates.ForgetWindow(b.Id);
        ThrowsDisposed(() => closing.Subscribe(static () => { }));
        call.Complete();
    }
    var graph = updates.Committed.Signals;
    Check(graph.Stacks.IsEmpty && graph.Values.IsEmpty && graph.Readers.IsEmpty && graph.Scopes.IsEmpty);
    Check(graph.Subscriptions.IsEmpty);
});

Test("stack handles follow live snapshots without capturing previews or retired windows", () =>
{
    var config = new StackConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate());
    var changed = Parse<WaylandWindowSnapshot>(Json(snapshot).Replace("Kitty", "Next"));
    Check(session.EvaluateCached(Cached() with { Snapshot = changed, TreeId = first.TreeId }).ReuseTree);
    Check(config.Stack.Front!.Title == changed.Title);
    session.EvaluatePreview(Preview());
    Check(config.Stack.Front.Title == changed.Title);
    session.WindowClosed(new(snapshot.Id));
    Check(config.Stack.Front is null);
    session.Evaluate(Evaluate());
    Check(Failure(() => session.InvokeKeyBinding(new("stale"))).Contains("disposed"));
    Check(Failure(() => session.InvokeKeyBinding(new("stale-target"))).Contains("disposed"));
    Check(config.Stack.Front!.Title == snapshot.Title);
});

Test("managed window signals track placement and preserve output and visibility semantics", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var x = updates.Create(20d);
    var outputs = updates.Create<IReadOnlyList<string>?>(["A", "B", "A"]);
    var opacity = updates.Create(.75f);
    var idle = updates.Create(false);
    var visible = updates.Create(true);
    var root = new ManagedWindow {
        VisibleOutputs = ["fallback"], Opacity = .3f,
        Signals = new() {
            Rect = updates.Computed(() => new ManagedWindowRectSnapshot { X = x.Value, Y = 1, Width = 500, Height = 320 }),
            Transform = updates.Computed(() => new ManagedWindowTransform { TranslateX = -x.Value, Scale = 2, ScaleY = .5 }),
            Workspace = updates.Create<WorkspaceId>("dev"), VisibleOutputs = outputs,
            Visible = visible, Idle = idle, Interactive = updates.Create(false),
            Tiled = updates.Create(true), AllowTearing = updates.Create(false),
            ForceRectSize = updates.Create(true), ZIndex = updates.Create(12), Opacity = opacity,
        },
    };
    updates.BeginRender();
    var before = new WireManagedWindow(root);
    updates.EndRender("window");
    Check(before.VisibleOutputs!.SequenceEqual(["A", "B"]) && before.WorkspaceName == "dev");
    Check(before is { Tiled: true, Interactive: false, ForceRectSize: true, AllowTearing: false, ZIndex: 12 });
    Check(before.Transform is { Opacity: .75f, TranslateX: -20, ScaleX: 2, ScaleY: .5 });
    x.Value = -10;
    outputs.Value = null;
    idle.Value = true;
    var after = new WireManagedWindow(root);
    Check(before.Rect!.X == 20 && after.Rect!.X == -10 && after.Transform.TranslateX == 10);
    Check(after.VisibleOutputs is null && after.Transform.Opacity == 0);
    outputs.Value = [];
    visible.Value = false;
    idle.Value = false;
    Check(new WireManagedWindow(root) is { VisibleOutputs.Count: 0, Transform.Opacity: 0 });
    visible.Value = true;
    Check(new WireManagedWindow(root).Transform.Opacity == .75f);
    Check(call.Complete()!.DirtyWindowIds.SequenceEqual(["window"]));
});

Test("label, image and style signals resolve to stable snapshots during rendering", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var title = updates.Create("first");
    var src = updates.Create("before.png");
    var fit = updates.Create(ImageFit.Cover);
    var visible = updates.Create(true);
    var size = updates.Create<Dimension>(12);
    var color = updates.Computed(() => visible.Value ? "#ffffff" : "#555555");
    var composition = new Box { Children = [
        new Label(title) { Style = new() {
            FontSize = 18, Width = 5, Signals = new() { Width = size, Color = color },
        } },
        new Image(src) { FitSignal = fit },
    ] };
    updates.BeginRender();
    var before = composition.ToWire((id, _) => id);
    updates.EndRender("viewer");
    title.Value = "after";
    src.Value = "after.png";
    fit.Value = ImageFit.Fill;
    visible.Value = false;
    size.Value = 28;
    var after = composition.ToWire((id, _) => id);
    var label = before.Children[0].Props;
    Check(label.Text == "first" && label.Style.Width?.Pixels == 12 && label.Style.Color == "#ffffff");
    Check(before.Children[1].Props is { Src: "before.png", Fit: "cover" });
    Check(after.Children[0].Props is { Text: "after", Style: { FontSize: 18, Color: "#555555" } });
    Check(after.Children[0].Props.Style.Width?.Pixels == 28);
    Check(after.Children[1].Props is { Src: "after.png", Fit: "fill" });
    Check(!Json(after).Contains("signals"));
    Check(Failure(() => _ = new Image(src) { Src = "ambiguous" }).Contains("already bound"));
    Check(Failure(() => _ = new Label(title) { Text = "ambiguous" }).Contains("already bound"));
    Check(call.Complete()!.DirtyWindowIds.SequenceEqual(["viewer"]));
});

Test("component effects run after render in phase order and release on removal, close and reload", () =>
{
    var config = new ComponentEffectConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    Check(session.EvaluateCandidatePreview(CandidatePreview()).Node.Props.Text == "waiting" && config.Log.Count == 0);
    var initial = session.EvaluatePreview(Preview());
    Check(initial.Node.Props.Text == "waiting" && initial.Updates is { DirtyWindowIds: ["1"] });
    Check(config.Log.SequenceEqual(["layout", "+1"]));
    var first = session.Evaluate(Evaluate());
    Check(first.Node.Props.Text == "ready" && config.Log.SequenceEqual(["layout", "+1", "cleanup1"]));
    Check(session.EvaluatePreview(Preview()).Node.Props.Text == "waiting");
    Check(session.EvaluateCandidatePreview(CandidatePreview()).Node.Props.Text == "waiting");
    session.EvaluateCached(Cached());
    Check(config.Log.Count == 3);
    config.Version = 2;
    session.EvaluateCached(Cached());
    Check(config.Log.TakeLast(3).SequenceEqual(["-1", "+2", "cleanup1"]));
    config.Version = 0;
    session.EvaluateCached(Cached());
    Check(config.Log.TakeLast(3).SequenceEqual(["-2", "unlayout", "cleanup2"]));
    config.Version = 3;
    session.Evaluate(Evaluate());
    session.WindowClosed(new(snapshot.Id));
    Check(config.Log.TakeLast(3).SequenceEqual(["-3", "unlayout", "cleanup3"]));
    session.Evaluate(Evaluate());
    session.LifecycleDisable(new("reload"));
    Check(config.Log.TakeLast(3).SequenceEqual(["-3", "unlayout", "cleanup3"]));
    var count = config.Log.Count;
    session.Dispose();
    Check(config.Log.Count == count);
});

Test("component dependencies use identity for references and SameValue for numbers", () =>
{
    var config = new ComponentDependencyConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));

    var first = new ComponentDependencyConfig.Record(42);
    var equal = new ComponentDependencyConfig.Record(42);
    Check(first == equal && !ReferenceEquals(first, equal));
    Render(first, 1);
    Render(first, 1);
    Render(equal, 2);
    Render(equal, 2);

    var text = new string('x', 3);
    var equalText = new string('x', 3);
    Check(text == equalText && !ReferenceEquals(text, equalText));
    Render(text, 3);
    Render(equalText, 3);
    Render(double.NaN, 4);
    Render(BitConverter.Int64BitsToDouble(0x7ff8_0000_0000_0001), 4);
    Render(0d, 5);
    var negativeZero = BitConverter.Int64BitsToDouble(long.MinValue);
    Render(negativeZero, 6);
    Render(negativeZero, 6);
    Render(0d, 7);

    void Render(object dependency, int runs)
    {
        config.Dependency = dependency;
        var result = session.Evaluate(Evaluate());
        Check(result.Node.Props.Text == runs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Check(config.MemoRuns == runs && config.EffectRuns == runs && config.LayoutRuns == runs);
    }
});

Test("preconfigured components retain state, refs and memos through the first live render", () =>
{
    var config = new ComponentConfig { Keys = "a" };
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    Check(session.EvaluatePreview(Preview()).Node.Children[0].Children[0].Props.Text == "a0");
    var state = config.State;
    var handle = config.Handle;
    handle.Current = 42;

    CheckRetained(session.EvaluatePreview(Preview()));
    CheckRetained(session.Evaluate(Evaluate()));

    void CheckRetained(EvaluationResult result)
    {
        Check(result.Node.Children[0].Children[0].Props.Text == "a0");
        Check(config.Initialized == 1 && config.Memos == 1);
        Check(ReferenceEquals(config.State, state) && ReferenceEquals(config.Handle, handle));
        Check(config.Handle.Current == 42);
    }
});

Test("initial preview publication rolls back effects and preview-only close cleans up the retry", () =>
{
    var config = new ComponentEffectConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    Check(Failure(() => session.Publish<EvaluatePreviewRequest, int>(snapshot.Id, Preview(), (s, r) => {
        Check(s.EvaluatePreview(r).Node.Props.Text == "waiting");
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(config.Log.SequenceEqual(["layout", "+1", "cleanup1", "-1", "unlayout"]));

    Check(session.EvaluatePreview(Preview()).Node.Props.Text == "waiting");
    Check(config.Log.TakeLast(2).SequenceEqual(["layout", "+1"]));
    Check(session.WindowClosed(new(snapshot.Id)).Invoked);
    Check(config.Log.TakeLast(3).SequenceEqual(["-1", "unlayout", "cleanup1"]));
    Check(!session.WindowClosed(new(snapshot.Id)).Invoked);
});

Test("component effect rollback releases new subscriptions and restores previous effects", () =>
{
    var config = new ComponentEffectConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    session.Evaluate(Evaluate());
    config.Version = 2;
    Check(Failure(() => session.Publish<EvaluateRequest, int>(snapshot.Id, Evaluate(), (s, r) => {
        s.Evaluate(r);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(config.Log.Where(x => x[0] is '+' or '-').SequenceEqual(["+1", "-1", "+2", "-2", "+1"]));
    config.Version = -1;
    Check(Failure(() => session.Evaluate(Evaluate())) == "effect failed");
    Check(config.Log.TakeLast(2).SequenceEqual(["-1", "+1"]));
    config.FailCleanup = true;
    Check(Failure(() => session.WindowClosed(new(snapshot.Id))).Contains("cleanup failed"));
    Check(config.Log.TakeLast(2).SequenceEqual(["-1", "unlayout"]));
    Check(!session.WindowClosed(new(snapshot.Id)).Invoked);
});

Test("keyed components clean up in mount order after reordering and remounting", () =>
{
    var config = new ComponentConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    session.Evaluate(Evaluate());
    config.Keys = "cba";
    session.EvaluateCached(Cached());
    Check(config.Unmounted.Count == 0);
    config.Keys = "ca";
    session.EvaluateCached(Cached());
    Check(config.Unmounted.SequenceEqual(['b']));
    config.Keys = "bca";
    session.EvaluateCached(Cached());
    session.WindowClosed(new(snapshot.Id));
    Check(config.Unmounted.SequenceEqual(['b', 'a', 'c', 'b']));
    config.Unmounted.Clear();
    config.Keys = "ab";
    session.Evaluate(Evaluate());
    config.Keys = "cba";
    session.EvaluateCached(Cached());
    config.Keys = "";
    session.EvaluateCached(Cached());
    Check(config.Unmounted.SequenceEqual(['a', 'b', 'c']));
});

Test("component state follows keys and windows across cache, preview, rollback and removal", () =>
{
    var config = new ComponentConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate()).Node;
    var click = first.Children[0].Props.OnClick!.Handler!.Id;
    var state = config.State;
    var derived = config.Derived;
    var handle = config.Handle;
    Check(ReferenceEquals(first, session.EvaluateCached(Cached()).Node));
    Check(session.InvokeHandler(Invoke(click)).Node!.Children[0].Children[0].Props.Text == "a2");
    Check(config.Initialized == 2 && config.Memos == 3 && config.State == state &&
        config.Derived == derived && config.Handle == handle);
    config.Keys = "ba";
    var reordered = session.EvaluateCached(Cached()).Node;
    Check(reordered.Children[1].Props.OnClick!.Handler!.Id == click && config.Memos == 3);
    Check(session.EvaluatePreview(Preview()).Node.Children[1].Children[0].Props.Text == "a0");
    Check(session.Evaluate(Evaluate(Parse<WaylandWindowSnapshot>(fixture.Replace("\"id\": \"1\"", "\"id\": \"2\"")))).Node.Children[1].Children[0].Props.Text == "a0");
    Check(Failure(() => session.Publish<InvokeHandlerRequest, int>(snapshot.Id, Invoke(click), (s, r) => {
        s.InvokeHandler(r);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(state.Peek() == 1 && derived.Peek() == 2);
    config.Keys = "";
    session.EvaluateCached(Cached());
    Check(!session.InvokeHandler(Invoke(click)).Invoked);
    Check(Failure(() => derived.Peek()).Contains("Component"));
    config.Keys = "a";
    Check(session.EvaluateCached(Cached()).Node.Children[0].Children[0].Props.Text == "a0");
    Check(config.State != state);
    var mounted = config.Derived;
    session.WindowClosed(new(snapshot.Id));
    Check(Failure(() => mounted.Peek()).Contains("Component"));
});

Test("reactive children retain handlers and isolate preview, failed publication and removed paths", () =>
{
    var config = new ReactiveConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    string Click(WireDecorationNode node) => Nodes(node).Single(n => n.Kind == "Button").Props.OnClick!.Handler!.Id;
    var id = Click(session.Evaluate(Evaluate()).Node);
    Check(Click(session.EvaluateCached(Cached()).Node) == id && config.Renders == 1);
    session.EvaluatePreview(Preview());
    Check(config.Renders == 2);
    Check(Failure(() => session.Publish(snapshot.Id, Invoke(id), static (s, r) => {
        s.InvokeHandler(r);
        return int.Parse("invalid");
    })).Contains("invalid"));
    Check(config.Renders == 3);
    Check(Click(session.EvaluateCached(Cached()).Node) == id && config.Renders == 3);
    var updated = session.InvokeHandler(Invoke(id));
    Check(Nodes(updated.Node!).Single(n => n.Kind == "Label").Props.Text == "a1" && config.Renders == 4);
    config.Prefix = "b";
    var changed = session.EvaluateCached(Cached());
    Check(Nodes(changed.Node).Single(n => n.Kind == "Label").Props.Text == "b1" && config.Renders == 5);
    config.Visible = false;
    session.EvaluateCached(Cached());
    Check(!session.InvokeHandler(Invoke(id)).Invoked);
    config.Visible = true;
    Check(Click(session.EvaluateCached(Cached()).Node) != id && config.Renders == 6);
    session.WindowClosed(new(snapshot.Id));
    session.EvaluateCached(Cached());
    Check(config.Renders == 7);
});

Test("window render inputs separate root, child and effect dependencies", () =>
{
    var config = new ReactiveConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    var first = session.Evaluate(Evaluate()).Node;
    var id = Nodes(first).Single(n => n.Kind == "Button").Props.OnClick!.Handler!.Id;
    Check(ReferenceEquals(first, session.EvaluateCached(Cached()).Node));
    Check(config.Roots == 1 && config.Renders == 1 && config.Effects == 2);
    var childOnly = session.InvokeHandler(Invoke(id));
    Check(config.Roots == 1 && config.Renders == 2 && config.Effects == 3);
    Check(ReferenceEquals(childOnly.Node, session.EvaluateCached(Cached()).Node));
    config.RootReadsCount = true;
    var root = session.EvaluateCached(Cached());
    Check(config.Roots == 2 && config.Renders == 2 && !root.ManagedWindow!.Visible);
    Check(Failure(() => session.Publish<InvokeHandlerRequest, int>(snapshot.Id, Invoke(id), static (s, r) => {
        s.InvokeHandler(r);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    Check(ReferenceEquals(root.Node, session.EvaluateCached(Cached()).Node));
    Check(config.Roots == 3 && config.Renders == 3);
    var changed = session.InvokeHandler(Invoke(id));
    Check(changed.ManagedWindow!.Visible && config.Roots == 4 && config.Renders == 4);
    session.Evaluate(Evaluate());
    Check(config.Roots == 5 && config.Renders == 5);
});

Test("component subscriptions survive rollback and detach from shared signals on removal and failed close", () =>
{
    var config = new SubscriptionConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    session.Evaluate(Evaluate());
    config.Version = 2;
    Check(Failure(() => session.Publish<EvaluateRequest, int>(snapshot.Id, Evaluate(), (s, r) => {
        s.Evaluate(r);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    session.InvokeKeyBinding(new("tick"));
    Check(config.Seen.SequenceEqual([1]));
    session.Evaluate(Evaluate());
    session.InvokeKeyBinding(new("tick"));
    Check(config.Seen.SequenceEqual([1, 2]));
    config.Version = 0;
    session.Evaluate(Evaluate());
    session.InvokeKeyBinding(new("tick"));
    Check(config.Seen.SequenceEqual([1, 2]));
    config.Version = 3;
    session.Evaluate(Evaluate());
    Check(Failure(() => session.Publish<WindowClosedRequest, int>(null, new(snapshot.Id), (s, r) => {
        s.WindowClosed(r);
        throw new InvalidOperationException("rejected");
    })) == "rejected");
    session.InvokeKeyBinding(new("tick"));
    Check(config.Seen.SequenceEqual([1, 2]));
});

Test("read-only subscriptions preserve notification order and roll back subscription edits", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<int> source;
    IDisposable first, second;
    var log = new List<string>();
    using (var call = updates.Begin()) {
        source = updates.Create(0);
        var parity = source.Map(n => n % 2);
        Action extra = () => log.Add("extra");
        IDisposable? other = null;
        first = parity.Subscribe(() => {
            log.Add("first");
            other!.Dispose();
            source.Subscribe(extra);
        });
        Action listener = () => log.Add("second");
        other = source.Subscribe(listener);
        second = parity.Subscribe(listener);
        source.Value = 0;
        source.Value = 2;
        Check(log.SequenceEqual(["first", "second"]));
        source.Value = 4;
        Check(log.SequenceEqual(["first", "second", "first", "extra"]));
        call.Complete();
    }
    using (updates.Begin()) {
        first.Dispose();
        source.Subscribe(() => log.Add("discard"));
        source.Value = 6;
        Check(log.TakeLast(2).SequenceEqual(["extra", "discard"]));
        log.Clear();
    }
    using (var call = updates.Begin()) {
        source.Value = 6;
        Check(log.SequenceEqual(["first", "extra"]));
        first.Dispose();
        second.Dispose();
        first.Dispose();
        source.Value = 7;
        Check(log.SequenceEqual(["first", "extra", "extra"]));
        call.Complete();
    }
});

Test("computed subscriptions are lazy, coalesce invalidations and follow conditional reads", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<int> source;
    ISignal<bool> enabled;
    IReadOnlySignal<int> derived;
    IDisposable subscription;
    var calls = 0;
    var runs = 0;
    using (var call = updates.Begin()) {
        source = updates.Create(0);
        enabled = updates.Create(true);
        derived = updates.Computed(() => { runs++; return enabled.Value ? source.Value % 2 : -1; });
        subscription = derived.Subscribe(() => calls++);
        source.Value = 1;
        Check(runs == 0 && calls == 0);
        Check(derived.Peek() == 1 && calls == 1 && runs == 1);
        source.Value = 2;
        source.Value = 3;
        Check(calls == 2 && runs == 1);
        Check(derived.Value == 1 && calls == 2 && runs == 2);
        source.Value = 4;
        Check(calls == 3 && derived.Peek() == 0 && calls == 4);
        call.Complete();
    }
    using (updates.Begin()) {
        enabled.Value = false;
        Check(derived.Value == -1 && calls == 6);
        source.Value = 7;
        Check(calls == 6);
        subscription.Dispose();
    }
    using (var call = updates.Begin()) {
        source.Value = 5;
        Check(calls == 7 && derived.Value == 1 && calls == 8);
        enabled.Value = false;
        Check(derived.Value == -1 && calls == 10);
        source.Value = 6;
        Check(calls == 10);
        subscription.Dispose();
        enabled.Value = true;
        Check(calls == 10);
        call.Complete();
    }
    var graph = updates.Committed.Signals;
    Check(graph.Subscriptions.IsEmpty && graph.Observations.IsEmpty && graph.Listeners.IsEmpty);
});

Test("subscribing to an already dirty computed coalesces writes until the next read", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var source = updates.Create(0);
    var runs = 0;
    var calls = 0;
    var derived = updates.Computed(() => { runs++; return source.Value % 2; });
    Check(derived.Peek() == 0);
    source.Value = 1;
    var subscription = derived.Subscribe(() => calls++);
    source.Value = 3;
    Check(calls == 0 && runs == 1);
    Check(derived.Peek() == 1 && calls == 1 && runs == 2);
    source.Value = 4;
    Check(calls == 2);
    subscription.Dispose();
    source.Value = 5;
    subscription = derived.Subscribe(() => calls++);
    source.Value = 7;
    Check(calls == 2 && derived.Value == 1 && calls == 2 && runs == 3);
    source.Value = 8;
    Check(calls == 3);
    subscription.Dispose();
    call.Complete();
});

Test("computed listeners may read immediately and retry an aborted first read", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<int> source;
    IReadOnlySignal<int> result;
    var seen = new List<int>();
    using (var call = updates.Begin()) {
        source = updates.Create(1);
        result = updates.Computed(() => source.Value + 1);
        result.Subscribe(() => seen.Add(result.Peek()));
        call.Complete();
    }
    using (updates.Begin()) Check(result.Peek() == 2);
    using (var call = updates.Begin()) {
        Check(result.Peek() == 2);
        source.Value = 2;
        Check(seen.SequenceEqual([2, 2, 3, 3]));
        call.Complete();
    }
});

Test("aborted window removal restores subscription ownership", () =>
{
    var updates = new RuntimeUpdates();
    IReadOnlySignal<string> original, replacement;
    using (var call = updates.Begin()) {
        original = updates.ObserveSignals(snapshot).Id;
        call.Complete();
    }
    using (updates.Begin()) {
        updates.ForgetWindow(snapshot.Id);
        replacement = updates.ObserveSignals(snapshot).Id;
        ThrowsDisposed(() => original.Subscribe(static () => { }));
    }
    using (var call = updates.Begin()) {
        ThrowsDisposed(() => replacement.Subscribe(static () => { }));
        original.Subscribe(static () => { }).Dispose();
        call.Complete();
    }
    Check(updates.Committed.Signals.Subscriptions.IsEmpty);
});

Test("floating-point signals distinguish signed zero and coalesce NaN payloads", () =>
{
    VerifyRepresentations(0d, BitConverter.Int64BitsToDouble(long.MinValue), double.NaN,
        BitConverter.Int64BitsToDouble(0x7ff8_0000_0000_0001), double.IsNegative);
    VerifyRepresentations(0f, BitConverter.Int32BitsToSingle(int.MinValue), float.NaN,
        BitConverter.Int32BitsToSingle(0x7fc0_0001), float.IsNegative);
    VerifyRepresentations((Half)0, BitConverter.Int16BitsToHalf(short.MinValue), Half.NaN,
        BitConverter.Int16BitsToHalf(0x7e01), Half.IsNegative);

    void VerifyRepresentations<T>(T positiveZero, T negativeZero, T nan, T otherNan, Func<T, bool> isNegative)
        where T : struct
    {
        Verify(positiveZero, negativeZero, nan, otherNan, isNegative);
        Verify<object>(positiveZero, negativeZero, nan, otherNan, value => isNegative((T)value));
        Verify<T?>(positiveZero, negativeZero, nan, otherNan, value => isNegative(value.GetValueOrDefault()));
    }

    void Verify<T>(T positiveZero, T negativeZero, T nan, T otherNan, Func<T, bool> isNegative)
    {
        var updates = new RuntimeUpdates();
        using var call = updates.Begin();
        var writable = updates.Create(positiveZero);
        var writes = 0;
        writable.Subscribe(() => writes++);
        writable.Value = positiveZero;
        Check(writes == 0);
        writable.Value = negativeZero;
        Check(writes == 1 && isNegative(writable.Peek()));
        writable.Value = positiveZero;
        Check(writes == 2 && !isNegative(writable.Peek()));
        writable.Value = nan;
        Check(writes == 3);
        writable.Value = otherNan;
        Check(writes == 3);

        T[] values = [positiveZero, negativeZero, positiveZero, nan, otherNan];
        var index = updates.Create(0);
        var computed = updates.Computed(() => values[index.Value]);
        _ = computed.Peek();
        var notifications = 0;
        computed.Subscribe(() => notifications++);
        Select(1, changed: true);
        Check(isNegative(computed.Peek()));
        Select(2, changed: true);
        Check(!isNegative(computed.Peek()));
        Select(3, changed: true);
        Select(4, changed: false);
        call.Complete();

        void Select(int next, bool changed)
        {
            var previous = notifications;
            index.Value = next;
            Check(notifications == previous + 1);
            _ = computed.Peek();
            Check(notifications == previous + (changed ? 2 : 1));
        }
    }
});

Test("window close detaches snapshot, animation and computed subscriptions", () =>
{
    var updates = new RuntimeUpdates();
    var changed = Parse<WaylandWindowSnapshot>(Json(snapshot).Replace("Kitty", "Changed"));
    IReadOnlySignal<int> title, length;
    using (var call = updates.Begin()) {
        var live = updates.ObserveSignals(snapshot);
        title = live.Title.Map(t => t?.Length ?? 0);
        length = updates.Computed(() => title.Value);
        var previous = length.Peek();
        var changes = 0;
        title.Subscribe(() => changes++);
        length.Subscribe(() => changes++);
        var animation = updates.Animation(new(snapshot.Id));
        var slide = new AnimationVariable("slide");
        Check(animation.Signal(slide).Peek() == 0);
        animation.Signal(slide).Subscribe(() => changes++);
        animation.Start(slide, new() { From = 1, To = 2, Duration = 100 });
        Check(changes == 1);
        updates.ObserveSignals(changed);
        Check(changes == 3 && length.Peek() != previous && changes == 4);
        updates.ForgetWindow(snapshot.Id);
        call.Complete();
    }
    CheckSubscriptionsCleared();
    using (var call = updates.Begin()) {
        var reopened = updates.ObserveSignals(snapshot);
        ThrowsDisposed(() => title.Subscribe(static () => { }));
        ThrowsDisposed(() => length.Subscribe(static () => { }));
        var currentTitle = reopened.Title.Map(t => t?.Length ?? 0);
        var currentLength = updates.Computed(() => currentTitle.Value);
        _ = currentLength.Peek();
        int titleChanges = 0, lengthChanges = 0;
        using (currentTitle.Subscribe(() => titleChanges++))
        using (currentLength.Subscribe(() => lengthChanges++))
            updates.ObserveSignals(changed);
        updates.ObserveSignals(snapshot);
        Check(titleChanges == 1 && lengthChanges == 1);
        call.Complete();
    }
    CheckSubscriptionsCleared();

    void CheckSubscriptionsCleared()
    {
        var graph = updates.Committed.Signals;
        Check(graph.Subscriptions.IsEmpty && graph.Observations.IsEmpty && graph.Listeners.IsEmpty);
    }
});

Test("mapped signals transform each read and track only the original sources", () =>
{
    var updates = new RuntimeUpdates();
    using var call = updates.Begin();
    var source = updates.Create(1);
    var offset = 0;
    var mapped = source.Map(x => x + offset).Map(x => $"{x % 2}");
    Check(mapped.Value == "1");
    offset = 1;
    Check(mapped.Value == "0");
    updates.BeginRender();
    Check(mapped.Peek() == "0");
    updates.EndRender("peek");
    updates.BeginRender();
    Check(mapped.Value == "0");
    updates.EndRender("reader");
    source.Value = 3;
    Check(mapped.Peek() == "0");
    Check(call.Complete() is { DirtyWindowIds: ["reader"] });
    Check(updates.Committed.Signals.Reads[new("reader")].SetEquals([source]));
    Check(updates.Committed.Signals.Listeners.IsEmpty);
});

Test("signal effects run synchronously, switch inputs and roll back disposal", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<bool> enabled;
    ISignal<int> count;
    IDisposable effect;
    var observed = new List<int>();
    using (var call = updates.Begin()) {
        enabled = updates.Create(true);
        count = updates.Create(1);
        var doubled = updates.Computed(() => 2 * count.Value);
        Check(doubled.Peek() == 2);
        effect = updates.Effect(() => observed.Add(enabled.Value ? doubled.Value : count.Peek()));
        Check(observed.SequenceEqual([2]));
        count.Value = 2;
        enabled.Value = false;
        count.Value = 3;
        Check(observed.SequenceEqual([2, 4, 2]));
        call.Complete();
    }
    using (updates.Begin()) {
        enabled.Value = true;
        effect.Dispose();
        count.Value = 4;
        Check(observed.SequenceEqual([2, 4, 2, 6]));
    }
    using (var call = updates.Begin()) {
        count.Value = 5;
        enabled.Value = true;
        effect.Dispose();
        effect.Dispose();
        count.Value = 6;
        Check(observed.SequenceEqual([2, 4, 2, 6, 10]));
        call.Complete();
    }
    Check(updates.Committed.Signals.Effects.IsEmpty && updates.Committed.Signals.Listeners.IsEmpty);
});

Test("effects release window inputs on close and skip disposed listeners", () =>
{
    var updates = new RuntimeUpdates();
    var window = new WaylandWindow(snapshot, _ => { });
    using var call = updates.Begin();
    var local = updates.WindowState(window, "local", () => 0);
    var shared = updates.Create(false);
    var runs = 0;
    IDisposable? second = null;
    var first = updates.Effect(() => { if (shared.Value) second?.Dispose(); });
    second = updates.Effect(() => { _ = shared.Value; runs++; });
    updates.Effect(() => { _ = local.Value; runs++; });
    shared.Value = true;
    Check(runs == 2);
    first.Dispose();
    updates.ForgetWindow(window.Id);
    ThrowsDisposed(() => local.Value = 1);
    Check(runs == 2);
    call.Complete();
    Check(updates.Committed.Signals.Effects.IsEmpty && updates.Committed.Signals.Listeners.IsEmpty);
});

Test("computed signals cache nested conditional reads across renders and rollback", () =>
{
    var updates = new RuntimeUpdates();
    ISignal<bool> enabled;
    ISignal<int> count;
    IReadOnlySignal<int> doubled;
    var runs = 0;
    using (var call = updates.Begin()) {
        enabled = updates.Create(true);
        count = updates.Create(1);
        var selected = updates.Computed(() => enabled.Value ? count.Value : 0);
        doubled = updates.Computed(() => { runs++; return 2 * selected.Value; });
        Check(runs == 0 && doubled.Peek() == 2);
        updates.BeginRender();
        Check(doubled.Value == 2 && runs == 1);
        updates.EndRender("1");
        call.Complete();
    }
    using (updates.Begin()) {
        count.Value = 4;
        Check(doubled.Peek() == 8 && runs == 2);
    }
    using (var call = updates.Begin()) {
        count.Value = 5;
        Check(runs == 2 && doubled.Value == 10 && runs == 3);
        Check(call.Complete()!.DirtyWindowIds.SequenceEqual(["1"]));
    }
    using (var call = updates.Begin()) {
        enabled.Value = false;
        updates.BeginRender();
        Check(doubled.Value == 0 && runs == 4);
        updates.EndRender("1");
        count.Value = 6;
        Check(doubled.Value == 0 && runs == 4);
        IReadOnlySignal<int> cycle = null!;
        cycle = updates.Computed(() => cycle.Value);
        Check(Failure(() => _ = cycle.Value).Contains("Circular"));
        Check(call.Complete() is { RuntimeDirty: true, DirtyWindowIds: ["1"], DirtyLayerIds: [] });
    }
});

Test("signals track conditional reads, local state, subscriptions and rollback", () =>
{
    var updates = new RuntimeUpdates();
    var window = new WaylandWindow(snapshot, _ => { });
    ISignal<int> source;
    ISignal<int> local;
    IReadOnlySignal<int> derived;
    var notifications = 0;
    void Changed() => notifications++;
    using (var call = updates.Begin()) {
        source = updates.Create(1);
        source.Changed += Changed;
        local = updates.WindowState(window, "counter", () => 0);
        local.Value = 2;
        local.Subscribe(Changed);
        local.Changed += Changed;
        derived = updates.Computed(() => source.Value + local.Value);
        updates.BeginRender();
        Check(derived.Value == 3);
        updates.EndRender("1");
        updates.BeginRender();
        Check(derived.Peek() == 3);
        updates.EndRender("2");
        call.Complete();
    }
    using (var call = updates.Begin()) {
        source.Value = 1;
        Check(notifications == 0 && call.Complete() is null);
    }
    using (updates.Begin()) {
        source.Changed -= Changed;
        source.Value = 5;
        updates.BeginRender();
        updates.EndRender("1");
    }
    using (var call = updates.Begin()) {
        Check(derived.Value == 3);
        source.Update(value => value + 1);
        source.Changed -= Changed;
        source.Value = 4;
        Check(notifications == 1 && derived.Value == 6);
        Check(call.Complete()!.DirtyWindowIds.SequenceEqual(["1"]));
    }
    using (var call = updates.Begin()) {
        updates.BeginRender();
        Check(ReferenceEquals(local, updates.WindowState(window, "counter", () => 99)));
        Check(local.Value == 2);
        updates.EndRender("1");
        source.Value = 8;
        Check(call.Complete() is { RuntimeDirty: true, DirtyWindowIds: ["1"], DirtyLayerIds: [] });
    }
    using (var call = updates.Begin()) {
        updates.ForgetWindow(window.Id);
        var reopened = new WaylandWindow(snapshot, _ => { });
        var replacement = updates.WindowState(reopened, "counter", () => 9);
        Check(!ReferenceEquals(local, replacement) && replacement.Value == 9);
        ThrowsDisposed(() => local.Value = 7);
        var ranUpdate = false;
        ThrowsDisposed(() => local.Update(value => {
            ranUpdate = true;
            return value + 1;
        }));
        ThrowsDisposed(() => local.Subscribe(Changed));
        ThrowsDisposed(() => local.Changed += Changed);
        Check(!ranUpdate && replacement.Value == 9 && notifications == 1);
        Check(call.Complete() is null);
        var graph = updates.Committed.Signals;
        Check(ReferenceEquals(graph.Local[(window.Id, "counter")], replacement));
        Check(!graph.Values.ContainsKey(local) && !graph.Readers.ContainsKey(local));
        Check(!graph.Subscriptions.ContainsKey(local) && !graph.Listeners.ContainsKey(local));
    }
    Check(Failure(() => source.Value = 9).Contains("active configuration"));
});

Test("cursor and pointer settings survive aborted callbacks", () =>
{
    var updates = new RuntimeUpdates();
    using (var call = updates.Begin()) {
        updates.Configure("original", 512);
        updates.BindWindowMoveModifier("Mod4");
        call.Complete();
    }
    using (updates.Begin()) {
        updates.Configure("discard", 1);
        updates.BindWindowMoveModifier("Alt");
    }
    using (var call = updates.Begin()) {
        Failure(() => updates.Configure("  "));
        Failure(() => updates.Configure("bad\0theme"));
        Failure(() => updates.Configure("test", 0));
        Failure(() => updates.BindWindowMoveModifier(" + "));
        Failure(() => updates.BindWindowMoveModifier("Super+Logo"));
        Failure(() => updates.BindWindowMoveModifier("Ctrl+F1"));
        updates.Reload();
        updates.BindWindowResizeModifier("Control + Mod1");
        var result = call.Complete()!;
        Check(result.Cursor is { Theme: "original", Size: 512, Reload: true });
        Check(result.Pointer is { WindowMoveModifier: "Mod4", WindowResizeModifier: "Control+Mod1" });
    }
});

Test("environment edits are local, ordered and discarded on abort", () =>
{
    var env = new RuntimeUpdates();
    var key = "SHOJI_TEST_" + Guid.NewGuid().ToString("N");
    using (var call = env.Begin()) {
        env.Apply(new Dictionary<string, string?> { [key] = "one", ["B"] = null });
        Check(env.Get(key) == "one" && env.Get("B") is null);
        Check(Environment.GetEnvironmentVariable(key) is null);
        Check(Failure(() => env.Set("A=B", "x")).Contains("Invalid environment"));
        Check(Failure(() => env.Set("X", "bad\0value")).Contains("Invalid environment"));
        env.Publish([key, "B", key]);
        var result = call.Complete()!.Env!;
        Check(result.Operations.Count == 2 && result.Publish.SequenceEqual(["B", key]));
    }
    using (env.Begin()) { env.Set(key, "discarded"); }
    var candidate = new RuntimeUpdates();
    candidate.Inherit(env);
    using (var call = candidate.Begin()) {
        Check(candidate.Get(key) == "one");
        candidate.Unset(key);
        Check(candidate.Get(key) is null);
        call.Complete();
    }
    using (env.Begin()) Check(env.Get(key) == "one");
    Check(Failure(() => env.Set(key, "late")).Contains("active configuration"));
});

Test("native arena ABI, ownership, size guards and exception containment", () => NativeAbiTests.Run(typeof(ExampleConfig).Assembly.Location, Evaluate(snapshot)));
Test("arena layout, Unicode, alignment and allocation failure", ArenaTests.Basics);
Test("payload-free success allocates no managed or native memory", ArenaTests.AllocationFreeAck);
Test("native graphs: wide/deep trees, actions, optional values and unsupported data", ArenaTests.Graphs);

Test("config assembly loading shares API identity", () =>
{
    var loader = new ConfigLoader(typeof(ExampleConfig).Assembly.Location);
    Check(loader.CreateConfig() is IWindowConfig);
    loader.Unload();
});

Test("lifecycle enable/disable called exactly once per generation", () =>
{
    var config = new LifecycleConfig();
    using var session = new RuntimeSession(config);
    session.LifecycleEnable(new("initial"));
    session.LifecycleEnable(new("initial"));
    session.LifecycleDisable(new("shutdown"));
    session.LifecycleDisable(new("shutdown"));
    Check(config.Enables == 1 && config.Disables == 1);
});

Test("handler IDs do not cross runtime generations", () =>
{
    using var oldSession = new RuntimeSession(new HandlerConfig());
    using var nextSession = new RuntimeSession(new HandlerConfig());
    var oldTree = oldSession.Evaluate(Evaluate(snapshot)).Node!;
    var nextTree = nextSession.Evaluate(Evaluate(snapshot)).Node!;
    var oldHandler = Nodes(oldTree).Single(node => node.Kind == "Button").Props.OnClick!.Handler!.Id;
    var nextHandler = Nodes(nextTree).Single(node => node.Kind == "Button").Props.OnClick!.Handler!.Id;
    Check(oldHandler != nextHandler);
    Check(nextSession.InvokeHandler(Invoke(oldHandler)).Invoked == false);
    Check(nextSession.InvokeHandler(Invoke(nextHandler)).Invoked == true);
});

Test("reload state reaches only the candidate until commit and survives a rejected attempt", () =>
{
    var path = typeof(ReloadFixtureConfig).Assembly.Location;
    var probe = Parse<WaylandWindowSnapshot>(fixture.Replace(snapshot.Title, "reload-state"));
    string? State(EvaluationResult result) => Nodes(result.Node).Single(n => n.Kind == "Label").Props.Text;
    Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", "日本語");
    try {
        using var host = new ConfigurationHost(path);
        host.LifecycleEnable(new("initial"));
        Check(State(host.Evaluate(Evaluate(probe))) == "0/初回");
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", "discarded");
        host.PrepareAssembly(new(path));
        Check(State(host.EvaluateCandidatePreview(new(probe, probe.Id, context))) == "1/日本語");
        Check(State(host.Evaluate(Evaluate(probe))) == "0/初回");
        host.AbortAssembly();
        Check(host.PendingUnloadCount == 0);
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", "restore");
        Check(Failure(() => host.PrepareAssembly(new(path))).Contains("restore failure"));
        Check(host.PendingUnloadCount == 0 && State(host.Evaluate(Evaluate(probe))) == "0/初回");
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", "accepted");
        host.PrepareAssembly(new(path));
        host.CommitAssembly();
        Check(host.PendingUnloadCount == 0 && State(host.Evaluate(Evaluate(probe))) == "1/日本語");
        host.PrepareAssembly(new(path));
        host.CommitAssembly();
        Check(host.PendingUnloadCount == 0 && State(host.Evaluate(Evaluate(probe))) == "2/accepted");
    } finally {
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", null);
    }
});

Test("failed persistence discards partial state without retaining the old configuration", () =>
{
    var path = typeof(ReloadFixtureConfig).Assembly.Location;
    var probe = Parse<WaylandWindowSnapshot>(fixture.Replace(snapshot.Title, "reload-state"));
    foreach (var failure in new[] { "persist", "reflection" }) {
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", failure);
        try {
            using var host = new ConfigurationHost(path);
            host.LifecycleEnable(new("initial"));
            Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
            host.PrepareAssembly(new(path));
            host.CommitAssembly();
            Check(host.PendingUnloadCount == 0);
            Check(Nodes(host.Evaluate(Evaluate(probe)).Node).Single(n => n.Kind == "Label").Props.Text == "0/初回");
        } finally {
            Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        }
    }
});

Test("collectible assembly reload releases handlers, tasks, timer, thread, event and GCHandle", () =>
{
    var marker = Path.GetTempFileName();
    Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_MARKER", marker);
    Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", "original");
    try {
        using var host = new ConfigurationHost(typeof(ReloadFixtureConfig).Assembly.Location);
        host.LifecycleEnable(new("initial"));
        var first = host.Evaluate(Evaluate()).Node;
        var oldHandler = Nodes(first).Single(node => node.Kind == "Button").Props.OnClick!.Handler!.Id;
        for (int i = 0; i < 20; i++) {
            var text = $"generation-{i}";
            Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", text);
            host.PrepareAssembly(new(typeof(ReloadFixtureConfig).Assembly.Location));
            var preview = host.EvaluateCandidatePreview(CandidatePreview());
            Check(Nodes(preview.Node).Single(node => node.Kind == "Label").Props.Text == text);
            Check(host.InvokeHandler(Invoke(oldHandler)).Invoked == (i == 0));
            host.CommitAssembly();
            Check(host.PendingUnloadCount == 0 && host.UnloadedCount == i + 1);
            Check(Nodes(host.Evaluate(Evaluate()).Node).Single(node => node.Kind == "Label").Props.Text == text);
            Check(!host.InvokeHandler(Invoke(oldHandler)).Invoked);
        }
        host.ShutdownAssemblies(); host.Dispose();
        Check(host.PendingUnloadCount == 0 && host.UnloadedCount == 21);
        var lines = File.ReadAllLines(marker);
        Check(lines.Count(line => line.StartsWith("dispose:")) == 21);
        Check(lines.Count(line => line.StartsWith("disable:")) == 21);
    } finally {
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_MARKER", null);
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", null);
        File.Delete(marker);
    }
});

Test("missing, broken, wrong entry and managed failures preserve active assembly and allow retry", () =>
{
    var broken = Path.GetTempFileName(); File.WriteAllText(broken, "not an assembly");
    Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", "retained");
    try {
        using var host = new ConfigurationHost(typeof(ReloadFixtureConfig).Assembly.Location);
        host.LifecycleEnable(new("initial"));
        void Prepare(string path) => host.PrepareAssembly(new(path));
        foreach (var path in new[] { broken + ".missing", broken, typeof(IWindowConfig).Assembly.Location }) {
            Failure(() => Prepare(path)); Check(host.PendingUnloadCount == 0);
        }
        foreach (var failure in new[] { "constructor", "enable", "render" }) {
            Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", failure);
            if (failure == "render") {
                Prepare(typeof(ReloadFixtureConfig).Assembly.Location);
                Check(Failure(() => host.EvaluateCandidatePreview(CandidatePreview())).Contains(failure));
                host.AbortAssembly();
            } else Check(Failure(() => Prepare(typeof(ReloadFixtureConfig).Assembly.Location)).Contains(failure));
            Check(host.PendingUnloadCount == 0, $"failed {failure} ALC leaked");
            Check(Nodes(host.Evaluate(Evaluate()).Node).Single(node => node.Kind == "Label").Props.Text == "retained");
        }
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", "disable");
        Prepare(typeof(ReloadFixtureConfig).Assembly.Location); host.CommitAssembly();
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        Prepare(typeof(ReloadFixtureConfig).Assembly.Location); host.CommitAssembly();
        Check(host.PendingUnloadCount == 0);
        Failure(() => host.CommitAssembly()); Failure(() => host.EvaluateCandidatePreview(CandidatePreview()));
    } finally {
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_TEXT", null);
        File.Delete(broken);
    }
});

[MethodImpl(MethodImplOptions.NoInlining)]
void ClearLeakedSubscription()
{
    var cleanup = (Action)AppDomain.CurrentDomain.GetData("ShojiWM.TestCleanup")!;
    AppDomain.CurrentDomain.SetData("ShojiWM.TestCleanup", null); cleanup();
}
Test("unload failure is diagnosed and prevents accumulating leaked generations", () =>
{
    try {
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", "leak");
        using var host = new ConfigurationHost(typeof(ReloadFixtureConfig).Assembly.Location);
        host.LifecycleEnable(new("initial"));
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        void Prepare() => host.PrepareAssembly(new(typeof(ReloadFixtureConfig).Assembly.Location));
        Prepare(); host.CommitAssembly(); Check(host.PendingUnloadCount == 1);
        Check(Failure(Prepare).StartsWith("unload:") && host.PendingUnloadCount == 1);
        host.Evaluate(Evaluate()); ClearLeakedSubscription(); host.VerifyUnloads();
        Check(host.PendingUnloadCount == 0); Prepare(); host.AbortAssembly(); Check(host.PendingUnloadCount == 0);
    } finally {
        Environment.SetEnvironmentVariable("SHOJI_TEST_CONFIG_FAILURE", null);
        if (AppDomain.CurrentDomain.GetData("ShojiWM.TestCleanup") is not null) ClearLeakedSubscription();
    }
});
Test("candidate config delta is buffered until commit and discarded on abort", () =>
{
    using var host = new ConfigurationHost(typeof(ReloadFixtureConfig).Assembly.Location);
    Check(host.LifecycleEnable(new("initial")).DebugConfig is not null);
    host.PrepareAssembly(new(typeof(ReloadFixtureConfig).Assembly.Location)); host.AbortAssembly();
    host.PrepareAssembly(new(typeof(ReloadFixtureConfig).Assembly.Location));
    var committed = host.CommitAssembly(); Check(committed.DebugConfig is not null);
    var roundtrip = Parse<AssemblyCommitResult>(Json(committed));
    Check(roundtrip.DebugConfig is not null && roundtrip.DebugConfig.FpsCounter == committed.DebugConfig!.FpsCounter);
});

Console.WriteLine($"{passed} tests passed");

sealed class LifecycleConfig : IWindowConfig
{
    public int Enables { get; private set; }
    public int Disables { get; private set; }
    public void OnEnable(string reason) => Enables++;
    private IPointerEvents? events;
    private void Move(ShojiWM.Wire.PointerMoveEventSnapshot snapshot) { }
    public void Configure(IConfigBuilder config)
    {
        events = config.Events;
        events.PointerMove += Move;
    }
    public void OnDisable(string reason)
    {
        events!.PointerMove -= Move;
        Disables++;
    }
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => new ClientWindow();
}

sealed class PreconfiguredAnimationConfig : IWindowConfig
{
    private readonly AnimationVariable slide = new("slide");
    public IReadOnlySignal<double> Progress { get; private set; } = null!;
    public List<double> FirstCommitValues { get; } = [];

    public void Configure(IConfigBuilder config)
    {
        config.Events.Open += window => {
            Progress = window.Animation.Signal(slide);
            window.Animation.Start(slide, new() { From = 10, To = 90, Duration = 100 });
        };
        config.Events.FirstCommit += window => FirstCommitValues.Add(window.Animation.Signal(slide).Peek());
    }

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => new ManagedWindow {
        Transform = new() { Signals = new() { TranslateX = window.Animation.Signal(slide) } },
        Children = [new ClientWindow()],
    };
}

sealed class ComponentArrayConfig : IWindowConfig
{
    private ISignal<ShaderUniformScalar[]> points = null!;
    public int Renders;

    public void Configure(IConfigBuilder config)
    {
        var old = config.Signals.Create(1f);
        var next = config.Signals.Create(1f);
        points = config.Signals.Create<ShaderUniformScalar[]>([0, new(old)]);
        config.Key.Bind("switch", "Super+F1", () => points.Value = [0, new(next)]);
        config.Key.Bind("old", "Super+F2", () => old.Value++);
        config.Key.Bind("next", "Super+F3", () => next.Value++);
        config.Key.Bind("resize", "Super+F4", () => points.Value = [0, new(next), 1, new(next)]);
    }

    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Renders++;
        return new ShaderEffect {
            Shader = new() { Input = EffectInput.FromShader(new() {
                Path = "points.glsl", Uniforms = [ShaderUniform.ComponentArray("points", 2, points)],
            }) },
        };
    }
}

sealed class UniformConfig : IWindowConfig
{
    private ISignal<int> level = null!;
    private ISignal<float[]> points = null!;
    private IDisposable? hold;
    public bool Shared;
    public int Renders, Roots, Clicked, ArrayReads;
    public void Configure(IConfigBuilder config)
    {
        level = config.Signals.Create(0);
        points = config.Signals.Create(new[] { 1f, 2f });
        config.Key.Bind("level", "Super+F5", () => level.Value++);
        config.Key.Bind("same", "Super+F6", () => level.Value += 2);
        config.Key.Bind("resize", "Super+F7", () => points.Value = [1, 2, 3, 4]);
        config.Key.Bind("hold", "Super+F8", () => hold = config.Runtime.SuppressSsdRebuild(
            new() { OnViolation = SsdRebuildPolicy.FallbackLast }));
        config.Key.Bind("release", "Super+F9", () => hold!.Dispose());
    }

    private EffectInput Input() => EffectInput.FromShader(new() {
        Path = "input.glsl", Uniforms = [ShaderUniform.Value("level", level.Map(n => (float)(n % 2)))],
    });
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Roots++;
        return new Box { Children = [
            new Component(_ => {
                Renders++;
                return new ShaderEffect {
                    Shader = new() {
                        Input = Input(),
                        Pipeline = [EffectStage.FromShader(new() {
                            Path = "points.glsl",
                            Uniforms = [ShaderUniform.Array("points", 2, points.Map(p => { ArrayReads++; return p; }))],
                        })],
                    },
                    Children = [new Button { OnClick = () => Clicked++ }],
                };
            }),
            Shared ? new Label(level.Map(n => n.ToString())) : new ClientWindow(),
        ] };
    }

    public WindowEffects? EvaluateWindowEffects(WaylandWindow window) => Shared ? null : new() {
        Behind = new() { Effect = new() { Input = Input() } },
    };
}

sealed class SuppressionConfig(bool cache, bool placementOnly = false) : IWindowConfig
{
    private ISignal<int> value = null!;
    private IDisposable? handle;
    public int Roots, Effects;
    public void Configure(IConfigBuilder config)
    {
        value = config.Signals.Create(0);
        config.Key.Bind("hold", "Super+F7", () => handle = config.Runtime.SuppressSsdRebuild(
            new() { OnViolation = SsdRebuildPolicy.FallbackLast, LayerIds = ["panel"] }));
        config.Key.Bind("write", "Super+F8", () => value.Value++);
        config.Key.Bind("release", "Super+F9", () => handle!.Dispose());
    }

    public WindowEffects? EvaluateLayerEffects(WaylandLayerSnapshot layer) => new() {
        Behind = new() { Effect = new() { Pipeline = [EffectStage.Noise(value.Value)] } },
    };
    public object? WindowRenderInputs(WaylandWindow window, RenderContext context) => cache ? true : null;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Roots++;
        return new ManagedWindow {
            Signals = new() { ZIndex = value },
            Children = [placementOnly ? new ClientWindow() : new Label(value.Map(x => x.ToString()))],
        };
    }
    public WindowEffects? EvaluateWindowEffects(WaylandWindow window)
    {
        Effects++;
        return null;
    }
}

sealed class PlacementConfig(bool fields) : IWindowConfig
{
    private ISignal<ManagedWindowRectSnapshot> rect = null!;
    public bool Managed = true;
    public WaylandWindow? Opened;
    public WindowPositionSnapshot? RenderRect, EffectRect, ClosedRect;
    private static ManagedWindowRectSnapshot At(double x) => new() { X = x, Y = 20, Width = 300, Height = 200 };

    public void Configure(IConfigBuilder config)
    {
        rect = config.Signals.Create(At(10));
        config.Events.Open += window => Opened = window;
        config.Events.Close += window => ClosedRect = window.Rect;
        config.Key.Bind("move", "Super+F8", () => rect.Value = At(35));
    }

    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => Managed;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        RenderRect = window.Rect;
        return Managed ? new ManagedWindow {
            Rect = fields ? At(0) : null,
            Signals = fields ? new() { RectX = rect.Map(r => r.X) } : new() { Rect = rect },
            Children = [new Box { Children = [
                new Button { OnClick = () => rect.Update(r => At(r.X + 1)) }, new ClientWindow(),
            ] }],
        } : new ClientWindow();
    }
    public WindowEffects? EvaluateWindowEffects(WaylandWindow window)
    {
        EffectRect = window.Rect;
        return null;
    }
}

sealed class TypedStateConfig : IWindowConfig
{
    private readonly WindowStateKey<bool> minimized = new("value", false);
    private readonly WindowStateKey<bool> independent = new("value", false);
    private readonly WindowStateKey<string> name;
    private ISignals signals = null!;
    public int Created;
    public WaylandWindow? LastWindow, Retained;
    public ISignal<bool>? LastSignal, RetainedSignal;

    public TypedStateConfig() => name = new("value", window => { Created++; return window.Id; });

    public void Configure(IConfigBuilder config)
    {
        signals = config.Signals;
        config.Events.Open += window => _ = window.State(name);
        config.Events.WindowMinimizeRequest += (window, request) => {
            LastWindow = window;
            LastSignal = window.State(minimized);
            LastSignal.Value = request.Minimized;
        };
        config.Key.Bind("old-window", "Super+F7", () => Retained!.State(minimized).Value = true);
        config.Key.Bind("old-signal", "Super+F8", () => RetainedSignal!.Value = true);
        WindowStateKey<int> cycle = null!;
        cycle = new("cycle", window => window.State(cycle).Value);
        config.Key.Bind("cycle", "Super+F9", () => LastWindow!.State(cycle));
    }

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        LastWindow = window;
        LastSignal = window.State(minimized);
        var text = string.Join(":", window.State(name).Value, window.State(independent).Value,
            signals.WindowState(window, "value", () => "legacy").Value);
        return new ManagedWindow {
            Signals = new() { Visible = LastSignal.Map(value => !value) },
            Children = [new Label { Text = text }],
        };
    }
}

sealed class WindowStateConfig : IWindowConfig
{
    public int Created { get; private set; }
    public bool Fail { get; set; } = true;
    private ISignals signals = null!;
    public void Configure(IConfigBuilder config) => signals = config.Signals;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        var state = signals.WindowState(window, "value", () => ++Created);
        return new Label { Text = state.Value.ToString() };
    }
    public void OnWindowClosed(string windowId)
    {
        if (Fail) throw new InvalidOperationException("listener failure");
    }
}

sealed class StackConfig : IWindowConfig
{
    public IWindowStack Stack = null!;
    private WaylandWindow? first;
    public void Configure(IConfigBuilder config)
    {
        Stack = config.CreateWindowStack();
        config.Events.Open += w => { first ??= w; Stack.Add(w); };
        config.Key.Bind("stale", "Super+F9", () => Stack.Remove(first!));
        config.Key.Bind("stale-target", "Super+F10", () => Stack.MoveAfter(Stack.Front!, first!));
    }
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => new ManagedWindow {
        Signals = new() { ZIndex = Stack.ZIndex(window) }, Children = [new ClientWindow()],
    };
}

sealed class NegotiationConfig : IWindowConfig
{
    private readonly WindowStateKey<int> count = new("count", 0);
    public List<string> Events = [];
    public WindowSignals? Policy;
    public bool TryClose;
    public int Count;
    public void Configure(IConfigBuilder config)
    {
        config.Events.Open += _ => Events.Add("open");
        config.Events.FirstCommit += _ => Events.Add("commit");
        config.Events.Close += _ => Events.Add("close");
        config.ConfigureDecoration((window, context) => {
            Policy = window.Signals;
            Count = ++window.State(count).Value;
            if (TryClose) window.Close();
            return context.ClientPreference ?? WindowDecorationModeSnapshot.Server;
        });
        void Replace() => config.ConfigureDecoration((_, _) => WindowDecorationModeSnapshot.Server);
        config.Key.Bind("replace", "Super+R", Replace);
        config.Key.Bind("reject", "Super+E", () => { Replace(); throw new Exception("rejected"); });
    }

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
        new Label { Text = window.State(count).Value.ToString() };
}

sealed class SurfacePolicyConfig : IWindowConfig
{
    private ISignal<bool> ignore = null!;
    public int Roots;
    public void Configure(IConfigBuilder config)
    {
        ignore = config.Signals.Create(false);
        config.Key.Bind("ignore", "Super+I", () => ignore.Value = true);
        config.Key.Bind("clear", "Super+C", () => ignore.Value = false);
    }
    public OpaqueRegionPolicy? WindowOpaqueRegion(WaylandWindow window) =>
        ignore.Value ? OpaqueRegionPolicy.Ignore : null;
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Roots++;
        return context.IsPreview
            ? new ManagedWindow { OpaqueRegion = OpaqueRegionPolicy.Trust, Children = [new ClientWindow()] }
            : new ClientWindow();
    }
}

sealed class BoundTransformConfig : IWindowConfig
{
    private ISignal<double> value = null!;
    public int Renders;
    public void Configure(IConfigBuilder config)
    {
        value = config.Signals.Create(.5);
        config.Events.Open += window => window.Transform = new() {
            TranslateX = 8, Opacity = .75, Signals = new() { OriginY = config.Signals.Create(.25) },
        };
        config.Key.Bind("fail", "Super+F", () => { value.Value = 2; throw new InvalidOperationException("rejected"); });
        config.Key.Bind("change", "Super+C", () => value.Value = 0);
    }
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Renders++;
        return new ManagedWindow {
            Transform = new() {
                Scale = 3, ScaleY = 1, TranslateY = 7,
                Signals = new() { OriginX = value, Scale = value, TranslateY = value.Map(x => -4 * x) },
            },
            Children = [new ClientWindow()],
        };
    }
}

sealed class TransformConfig : IWindowConfig
{
    private WaylandWindow current = null!;
    public void Configure(IConfigBuilder config)
    {
        config.Events.Open += window => {
            current = window;
            window.Transform = new() { TranslateX = 12 };
        };
        config.Key.Bind("move", "Super+M", () => current.Transform = new() { TranslateX = 24 });
        config.Key.Bind("fail", "Super+F", () => {
            current.Transform = new() { TranslateX = 99 };
            throw new InvalidOperationException("rejected");
        });
    }
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        if (context.IsPreview) window.Transform = window.Transform with { TranslateX = 42 };
        return new ClientWindow();
    }
}

sealed class LiveWindowConfig : IWindowConfig
{
    public int Roots;
    public WindowSignals? Live;
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        if (!context.IsPreview) {
            Live = window.Signals;
            Roots++;
        }
        return new Label(window.Signals.Title);
    }
}

sealed class LivePositionConfig : IWindowConfig
{
    public WaylandWindow? Opened { get; private set; }
    public int Renders { get; private set; }

    public void Configure(IConfigBuilder config) => config.Events.Open += window => Opened = window;
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Renders++;
        return new Label { Text = window.Position.Width.ToString(System.Globalization.CultureInfo.InvariantCulture) };
    }
}

sealed class DirectWindowPropertiesConfig : IWindowConfig
{
    public WaylandWindow? Opened { get; private set; }
    public int Renders { get; private set; }

    public void Configure(IConfigBuilder config) => config.Events.Open += window => Opened = window;
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Renders++;
        return new Label { Text = $"{window.Title}:{window.IsFocused}" };
    }
}

sealed class SubscriptionConfig : IWindowConfig
{
    public int Version = 1;
    public List<int> Seen = [];
    private ISignal<int> count = null!;
    public void Configure(IConfigBuilder config)
    {
        count = config.Signals.Create(0);
        config.Key.Bind("tick", "Super+F9", () => count.Value++);
    }
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        var version = Version;
        return version == 0 ? new Box() : new Component(hooks => {
            hooks.UseEffect(() => {
                var state = new { Version = version };
                return count.Subscribe(() => Seen.Add(state.Version)).Dispose;
            }, version);
            return new Label { Text = "subscribed" };
        });
    }
}

sealed class ComponentEffectConfig : IWindowConfig
{
    public int Version = 1;
    public bool FailCleanup;
    public List<string> Log = [];
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => Version;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        var version = Version;
        return version == 0 ? new Box() : new Component(hooks => {
            var ready = hooks.UseState(false);
            hooks.UseEffect(() => {
                if (version < 0) throw new InvalidOperationException("effect failed");
                Log.Add("+" + version);
                return () => {
                    Log.Add("-" + version);
                    if (FailCleanup) throw new InvalidOperationException("cleanup failed");
                };
            }, version);
            hooks.UseLayoutEffect(() => {
                ready.Value = true;
                Log.Add("layout");
                return () => Log.Add("unlayout");
            });
            hooks.OnCleanup(() => Log.Add("cleanup" + version));
            return new Label { Text = ready.Value ? "ready" : "waiting" };
        });
    }
}

sealed class ComponentDependencyConfig : IWindowConfig
{
    internal sealed record Record(int Value);
    public object? Dependency { get; set; }
    public int MemoRuns { get; private set; }
    public int EffectRuns { get; private set; }
    public int LayoutRuns { get; private set; }

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => new Component(hooks => {
        var memo = hooks.UseMemo(() => ++MemoRuns, Dependency);
        hooks.UseEffect(() => EffectRuns++, Dependency);
        hooks.UseLayoutEffect(() => LayoutRuns++, Dependency);
        return new Label { Text = memo.ToString(System.Globalization.CultureInfo.InvariantCulture) };
    });
}

sealed class ComponentConfig : IWindowConfig
{
    public string Keys = "ab";
    public List<char> Unmounted { get; } = [];
    public int Initialized, Memos;
    public ISignal<int> State = null!;
    public IReadOnlySignal<int> Derived = null!;
    public ComponentRef<int> Handle = null!;
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => Keys;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => new Box {
        Children = Keys.Select(key => new Component(hooks => {
            var state = hooks.UseState(() => { Initialized++; return 0; });
            hooks.UseEffect(() => () => Unmounted.Add(key));
            var twice = hooks.UseComputed(() => state.Value * 2);
            var handle = hooks.UseRef(0);
            if (key == 'a') (State, Derived, Handle) = (state, twice, handle);
            var value = twice.Value;
            var text = hooks.UseMemo(() => { Memos++; return key.ToString() + value; }, value);
            return new Button { OnClick = () => state.Value++, Children = [new Label { Text = text }] };
        }) { Key = key.ToString() }).ToArray(),
    };
}

sealed class ReactiveConfig : IWindowConfig
{
    private ISignal<int> count = null!;
    public string Prefix = "a";
    public int Renders;
    public int Roots;
    public int Effects;
    public bool RootReadsCount;
    public bool Visible = true;
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => (Prefix, Visible, RootReadsCount);
    public WindowEffects? EvaluateWindowEffects(WaylandWindow window)
    {
        Effects++;
        _ = count.Value;
        return null;
    }
    public void Configure(IConfigBuilder config) => count = config.Signals.Create(0);
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Roots++;
        return new ManagedWindow {
            Visible = !RootReadsCount || count.Value % 2 == 0,
            ReactiveChildren = Visible ? new(() => {
                Renders++;
                return [new Box { Children = [
                    new Label { Text = Prefix + count.Value },
                    new Button { OnClick = () => count.Value++ }
                ] }];
            }, Prefix) : null,
        };
    }
}

sealed class PreviewActionConfig(string previewId, string otherId) : IWindowConfig
{
    private WaylandWindow? other;

    private void Send(WaylandWindow window)
    {
        window.Focus();
        other!.Close();
    }

    public void Configure(IConfigBuilder config)
    {
        config.Events.Open += window => {
            if (window.Id == otherId) other = window;
            if (window.Id == previewId) Send(window);
        };
        config.Events.Close += window => {
            if (window.Id == previewId) other!.Focus();
        };
        config.Key.Bind("restore", "Super+r", () => other!.Maximize());
    }

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
        new Button { OnClick = () => Send(window), Children = [new ClientWindow()] };
}

sealed class DefaultCompositionConfig : IWindowConfig
{
    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => DefaultWindowComposition.Render(window);
}

sealed class OrderedWindowActionConfig : IWindowConfig
{
    public Dictionary<string, WaylandWindow> Windows { get; } = [];
    public Action Send { get; set; } = static () => { };

    public void Configure(IConfigBuilder config)
    {
        config.Events.Open += window => Windows[window.Id] = window;
        config.Key.Bind("send", "Super+s", () => Send());
    }

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) => new ClientWindow();
}

sealed class HandlerConfig : IWindowConfig
{
    public int LiveClicks { get; private set; }
    public int PreviewClicks { get; private set; }
    public bool ShowButton { get; set; } = true;
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        if (context.IsPreview) window.Close(); // Preview commands are suppressed.
        return new WindowBorder
        {
            Children = ShowButton
                ? [new ClientWindow(), new Button { OnClick = () => { if (context.IsPreview) PreviewClicks++; else LiveClicks++; } }]
                : [new ClientWindow()],
        };
    }
}

sealed class RejectedRenderConfig : IWindowConfig
{
    public bool Reject { get; set; }
    public string? LastTitle { get; private set; }
    public List<bool> Clicks { get; } = [];
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        LastTitle = window.Title;
        var rejected = Reject;
        return new WindowBorder
        {
            Children = [new Button {
                OnClick = () => Clicks.Add(rejected),
                Style = new() { FontWeight = rejected ? (FontWeight)"invalid" : null }
            }, new ClientWindow()],
        };
    }
}
