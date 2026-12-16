using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    private readonly UnknownSignalDiagnostics? unknownSignalDiagnostics = UnknownSignalDiagnostics.Create();
}

internal sealed class UnknownSignalDiagnostics(int depth)
{
    private sealed class SignalReport(ulong id)
    {
        internal ulong Id { get; } = id;
        internal ulong Count { get; set; }
        internal HashSet<string> Sites { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConditionalWeakTable<object, SignalReport> signals = new();
    private ulong nextId;

    internal static UnknownSignalDiagnostics? Create()
    {
        if (Environment.GetEnvironmentVariable("SHOJI_SIGNAL_UNKNOWN_DEBUG") is null or "" or "0") return null;
        var rawDepth = Environment.GetEnvironmentVariable("SHOJI_SIGNAL_UNKNOWN_DEBUG_FRAMES");
        var depth = double.TryParse(rawDepth, NumberStyles.Float, CultureInfo.InvariantCulture, out var frames)
            && double.IsFinite(frames) && frames > 0 ? (int)Math.Min(frames, 32) : 6;
        return new(depth);
    }

    internal void Report(object signal)
    {
        if (!signals.TryGetValue(signal, out var report)) {
            report = new(++nextId);
            signals.Add(signal, report);
        }
        report.Count++;

        var frames = CallerFrames();
        var site = frames.Count == 0 ? "<no-frame>" : frames[0];
        if (!report.Sites.Add(site)) return;
        Console.Error.WriteLine($"[shoji_wm/unknown-signal] signal#{report.Id} written without scoped dependency " +
            $"(count={report.Count}); top frames:\n  {string.Join("\n  ", frames)}");
    }

    private List<string> CallerFrames()
    {
        var frames = new List<string>(depth);
        if (depth == 0) return frames;
        var stack = new StackTrace(fNeedFileInfo: true);
        for (var index = 0; index < stack.FrameCount && frames.Count < depth; index++) {
            if (stack.GetFrame(index) is not { } frame || frame.GetMethod() is not { } method) continue;
            var assembly = method.Module.Assembly;
            if (frames.Count == 0 && (assembly == typeof(RuntimeUpdates).Assembly ||
                assembly == typeof(ISignal<>).Assembly || assembly == typeof(object).Assembly)) continue;

            var name = $"at {method.DeclaringType?.FullName}.{method.Name}";
            if (frame.GetFileName() is { } file)
                name += $" in {file}:line {frame.GetFileLineNumber()}:{frame.GetFileColumnNumber()}";
            else if (frame.GetILOffset() is >= 0 and var offset)
                name += $" +0x{offset:x}";
            frames.Add(name);
        }
        return frames;
    }
}
