using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ShojiWM.Tools;

internal static class NestedValidation
{
    internal static void Run(string root)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux is required");
        Validation.UpstreamClean(root);
        foreach (var project in new[] { "ShojiWM.Runtime", "ShojiWM.NestedTests", "ShojiWM.Desktop" })
            Validation.RunProcess(root, "dotnet", ["build", $"dotnet/{project}", "-c", "Release"]);

        Validation.RunProcess(root, "cargo", ["build", "--locked", "--offline"]);
        Validation.RunProcess(root, "cargo", ["build", "--locked", "--offline", "--example", "decoration-probe", "--example", "layer-probe", "--example", "workspace-probe"]);
        var dir = Directory.CreateTempSubdirectory("shoji-nested-");
        try { Exercise(root, dir.FullName); }
        finally {
            dir.Delete(recursive: true);
            Validation.UpstreamClean(root);
        }
    }

    private static void Exercise(string root, string dir)
    {
        // Keep the asset root distinct from both cwd and the staged DLL.
        var config = Directory.CreateDirectory(Path.Combine(dir, "config")).FullName;
        var probes = Directory.CreateDirectory(Path.Combine(dir, "probes")).FullName;
        File.WriteAllText(Path.Combine(probes, "probe.sh"), """
            set -eu
            name=$1
            log="$name.log"
            first=0
            if [ ! -s "$log" ]; then first=1; fi
            printf '%s %s %s\n' "$$" "$NESTED_SHARED" "$NESTED_LOCAL" >> "$log"
            case "$name" in
                never) exit 1 ;;
                failure) exit "$first" ;;
                keep) [ "$first" = 0 ] || exit 0 ;;
                restart|original|replacement) ;;
                *) exit 0 ;;
            esac
            # Stop even if the test aborts or the compositor exits without reaping services.
            parent=$PPID
            while [ -d "/proc/$parent" ] && [ -f probe.sh ]; do sleep 0.1; done
            """);
        int[] Starts(string name)
        {
            var path = Path.Combine(probes, name + ".log");
            if (!File.Exists(path)) return [];
            return File.ReadAllLines(path).Select(line => line.Split(' '))
                .Where(fields => fields is [_, "shared", "local"]).Select(fields => int.Parse(fields[0])).ToArray();
        }
        bool Reaped(string name, int count)
        {
            var pids = Starts(name);
            return pids.Length == count && pids.All(pid => !Directory.Exists($"/proc/{pid}"));
        }

        var assembly = Dll("ShojiWM.NestedTests");
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(assembly)!))
            File.Copy(path, Path.Combine(config, Path.GetFileName(path)));
        foreach (var (name, color) in new[] { ("off", "#6bcdef"), ("on", "#ed8721") })
            File.WriteAllText(Path.Combine(config, name + ".svg"), $"""
                <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24">
                    <rect width="24" height="24" fill="{color}"/>
                </svg>
                """);
        File.WriteAllText(Path.Combine(config, "marker.frag"), """
            uniform vec3 marker_rgb;
            vec4 shader_main(EffectContext effect) {
                return vec4(marker_rgb, 1.0);
            }
            """);
        File.WriteAllText(Path.Combine(config, "strip.frag"), """
            uniform vec2 strip_pairs[2];
            uniform vec2 strip_color;
            vec4 shader_main(EffectContext effect) {
                return vec4(strip_pairs[0].x * strip_pairs[1].y,
                            strip_color.x - strip_color.y, strip_color.y, 1.0);
            }
            """);
        // A wildcard cookie matches the display number allocated by -displayfd.
        var auth = Path.Combine(dir, "Xauthority");
        File.WriteAllBytes(auth, [0xff, 0xff, 0, 0, 0, 0, 0, 18, .. "MIT-MAGIC-COOKIE-1"u8, 0, 16,
            .. RandomNumberGenerator.GetBytes(16)]);
        var env = new Dictionary<string, string> {
            ["HOME"] = dir, ["XDG_RUNTIME_DIR"] = dir, ["XDG_CONFIG_HOME"] = dir,
            ["XDG_DATA_HOME"] = dir, ["XDG_CACHE_HOME"] = dir, ["XDG_STATE_HOME"] = dir, ["XAUTHORITY"] = auth,
            ["SHOJI_PUBLISH_ACTIVATION_ENV"] = "0", ["SHOJI_XWAYLAND_SATELLITE"] = "off",
            ["LIBGL_ALWAYS_SOFTWARE"] = "1", ["__GLX_VENDOR_LIBRARY_NAME"] = "mesa",
        };
        const string mesa = "/usr/share/glvnd/egl_vendor.d/50_mesa.json";
        if (File.Exists(mesa)) env["__EGL_VENDOR_LIBRARY_FILENAMES"] = mesa;

        var probePath = Path.Combine(root, "target/debug/examples/decoration-probe");
        var layerPath = Path.Combine(root, "target/debug/examples/layer-probe");
        Process Start(string file, params string[] args)
        {
            var info = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = dir,
                RedirectStandardInput = file == probePath || file == layerPath,
                RedirectStandardOutput = file == "Xvfb" || file == probePath };
            foreach (var key in info.Environment.Keys.ToArray())
                if (key.StartsWith("SHOJI_", StringComparison.Ordinal) ||
                    key is "WAYLAND_DISPLAY" or "WAYLAND_SOCKET" or "DISPLAY" or "DBUS_SESSION_BUS_ADDRESS")
                    info.Environment.Remove(key);
            foreach (var (key, value) in env) info.Environment[key] = value;
            foreach (var arg in args) info.ArgumentList.Add(arg);
            return Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {file}");
        }

        void Input(params string[] args)
        {
            using var command = Start("xdotool", args);
            if (!command.WaitForExit(5000)) command.Kill();
            if (!command.HasExited || command.ExitCode != 0)
                throw new Exception($"xdotool failed: {string.Join(' ', args)}");
        }

        void Key(string chord) => Input("key", "--delay", "70", chord);

        string Dll(string project) => Path.Combine(root, $"dotnet/{project}/bin/Release/net10.0/{project}.dll");
        using var x = Start("Xvfb", "-noreset", "-displayfd", "1", "-nolisten", "tcp", "-auth", auth,
            "-screen", "0", "1600x1000x24", "-fbdir", dir);
        Process? wm = null, client = null, second = null, probe = null, layer = null;
        try {
            var number = x.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (!uint.TryParse(number, out var display)) throw new Exception("Xvfb did not allocate a display");
            env["DISPLAY"] = $":{display}";
            wm = Start(Path.Combine(root, "target/debug/ShojiWM-dotnet"), "--log-off",
                "--decoration-runtime", Dll("ShojiWM.Runtime"), "--config", Path.Combine(config, Path.GetFileName(assembly)));

            void Until(string stage, Func<bool> ready)
            {
                var timer = Stopwatch.StartNew();
                while (!ready()) {
                    if (wm.HasExited || x.HasExited || client?.HasExited == true || second?.HasExited == true || layer?.HasExited == true)
                        throw new Exception($"Unexpected process exit during {stage}");
                    if (timer.Elapsed.TotalSeconds > 15)
                        throw new TimeoutException($"{stage} timed out ({string.Join(", ", Directory.GetFiles(dir).Select(Path.GetFileName))})");
                    Thread.Sleep(20);
                }
                Console.WriteLine($"PASS {stage}");
            }

            string? Wayland() => Directory.GetFiles(dir, "wayland-*").SingleOrDefault(p => !p.EndsWith(".lock"));
            Until("Wayland display", () => Wayland() is not null);
            var socket = Path.Combine(dir, $"shojiwm-{Path.GetFileName(Wayland())}.sock");
            Until("IPC socket for the active display", () => File.Exists(socket));
            env["WAYLAND_DISPLAY"] = Wayland()!;
            // Keep the pointer clear of the titlebar until the hit test.
            Input("mousemove", "700", "500");
            client = Start("weston-simple-shm");
            using var frame = new Frame(Path.Combine(dir, "Xvfb_screen0"));
            int start = -1;
            void Activate(string previous, string target, int count = 2)
            {
                using var workspace = Start(Path.Combine(root, "target/debug/examples/workspace-probe"), previous, target, count.ToString());
                if (!workspace.WaitForExit(5000)) {
                    workspace.Kill();
                    workspace.WaitForExit();
                    throw new TimeoutException($"Workspace activation timed out: {previous} -> {target}");
                }
                if (workspace.ExitCode != 0) throw new Exception($"Workspace activation failed: {previous} -> {target}");
            }
            Until("initial C# decoration", () => (start = frame.Marker(0x1375cd)) >= 0);
            int top = frame.Row;
            int assetsRow = top + 28 + 6;
            Until("relative SVG and initial label", () => frame.Assets(start, assetsRow, false));
            // Separate focus from key injection: key releases after quit
            // must not be addressed to an already destroyed X11 window.
            Input("search", "--onlyvisible", "--name", "^Smithay$", "windowfocus", "--sync");
            Until("service restart policies and process environment", () =>
                Reaped("failure", 2) && Reaped("never", 1) && Starts("keep").Length == 2 &&
                Starts("restart").Length == 1 && Starts("original").Length == 1 &&
                Starts("session").Length == 1 && Starts("version").Length == 1);
            var original = Starts("original")[0];
            var restart = Starts("restart")[0];
            var keep = Starts("keep")[1];
            Key("Super_L+F11");
            Until("live service replacement, once and spawn", () =>
                Reaped("failure", 3) && Reaped("never", 2) &&
                Starts("live").Length == 1 && Starts("spawn").Length == 1 && Starts("replacement").Length == 1 &&
                !Directory.Exists($"/proc/{original}") && Starts("version").Length == 2 &&
                Starts("restart").Length == 2 && !Directory.Exists($"/proc/{restart}"));
            var replacement = Starts("replacement")[0];
            Activate("main", "work");
            Until("workspace activation hides the client", () => frame.Marker(0x1375cd) < 0 && frame.Marker(0x00ff00) < 0);
            Activate("work", "main");
            Until("returning to main restores the client", () => frame.Marker(0x1375cd) == start);
            try {
                Input("keydown", "Super_L");
                try {
                    Input("keydown", "j");
                    Until("key press updates decoration color", () => frame.Marker(0xda6921) == start);
                } finally {
                    Input("keyup", "j");
                }
                Until("key release updates decoration color", () => frame.Marker(0x613db7) == start);
                Input("mousemove", (start + 128).ToString(), (top + 128).ToString());
                Input("click", "4");
                Until("wheel up updates decoration color", () => frame.Marker(0xad4263) == start);
                Input("click", "5");
                Until("wheel down updates decoration color", () => frame.Marker(0x3ca7cb) == start);
                Input("click", "4");
                Until("replacement wheel up binding updates decoration color", () => frame.Marker(0x73ca46) == start);
            } finally {
                Input("keyup", "Super_L");
                Input("mousemove", "700", "500");
            }
            void WithControl(Action move)
            {
                try {
                    Input("keydown", "Control_L");
                    move();
                } finally {
                    Input("keyup", "Control_L");
                }
            }
            var left = (start + 100).ToString();
            var right = (start + 155).ToString();
            var clientY = (top + 128).ToString();
            try {
                Key("Super_L+p");
                WithControl(() => {
                    Input("mousemove", left, clientY);
                    Until("synchronous pointer motion updates decoration color", () => frame.Marker(0xf14682) == start);
                    Input("mousemove", right, clientY);
                    Until("asynchronous pointer motion updates decoration color", () => frame.Marker(0x7264dc) == start);
                });
                Key("Super_L+k");
                Until("pointer motion bindings are removed", () => frame.Marker(0xac3251) == start);
                WithControl(() => {
                    Input("mousemove", left, clientY);
                    Input("mousemove", right, clientY);
                });
                Key("Super_L+l");
                Until("removed pointer motion bindings leave callback counts unchanged", () => frame.Marker(0x297d95) == start);
            } finally {
                Input("mousemove", "700", "500");
            }
            Key("Super_L+F8");
            Until("key updates decoration color", () => frame.Marker(0xde3174) == start);
            Until("shader input paints the marker strip", () => frame.Marker(0x00ff00) == start);
            Key("Super_L+F6");
            Until("uniform updates while decoration is held", () =>
                frame.Marker(0xff00ff) == start && frame.Marker(0xde3174) == start && frame.Assets(start, assetsRow, false));
            Key("Super_L+u");
            Until("second array element updates independently while held", () =>
                frame.Marker(0x0000ff) == start && frame.Marker(0xff00ff) < 0 && frame.Marker(0xde3174) == start);
            Key("Super_L+u");
            Until("restored array component repaints the strip", () => frame.Marker(0xff00ff) == start);
            Key("Super_L+F1");
            Until("placement signals move held decoration", () =>
                frame.Marker(0xde3174) == start + 32 && frame.Row == top + 48 &&
                frame.Assets(start + 32, assetsRow + 48, false));
            Key("Super_L+F3");
            // The new 320x288 rectangle determines the center used by the scale.
            Until("placement size changes the scale origin", () =>
                frame.Marker(0xde3174) == start + 32 + 80 && frame.Row == top + 48 + 72);
            Key("Super_L+F3");
            Until("scale reset preserves the shader strip", () =>
                frame.Marker(0xde3174) == start + 32 && frame.Row == top + 48 && frame.Marker(0xff00ff) == start + 32);
            Key("Super_L+F1");
            Until("placement reset before animation", () => frame.Marker(0xde3174) == start && frame.Row == top);
            Slide(socket);
            Until("intermediate animation frame", () => frame.Marker(0xde3174) - start is > 1 and < 63);
            Until("final transform with held decoration", () => frame.Marker(0xde3174) == start + 64);
            Key("Super_L+F7");
            Until("release applies delayed decoration", () => frame.Marker(0xf26734) == start + 64);
            Until("signal updates SVG and label after release", () => frame.Assets(start + 64, assetsRow, true));
            Key("Super_L+F5");
            Until("removing the label clears previous glyphs", () => frame.Assets(start + 64, assetsRow, true, hidden: true));
            layer = Start(layerPath);
            Until("layer and child popup shaders", () => frame.SurfaceColors(0xffff00, 0x00ffff));
            Key("Super_L+F12");
            Until("signal updates layer and preserves cached popup", () => frame.SurfaceColors(0xff0000, 0x00ffff));
            Key("Super_L+b");
            Until("popup-only signal invalidates the popup cache", () => frame.SurfaceColors(0xff0000, 0x00ff00));
            Key("Super_L+n");
            Until("layer repaints while the popup update is held", () => frame.SurfaceColors(0xffff00, 0x00ff00));
            Key("Super_L+F7");
            Until("release flushes the pending popup update", () => frame.SurfaceColors(0xffff00, 0x00ffff));
            Key("Super_L+F12");
            Until("layer changes independently after release", () => frame.SurfaceColors(0xff0000, 0x00ffff));
            foreach (var protocol in new[] { "kde", "xdg" }) {
                probe = Start(probePath, protocol);
                void Negotiate(string command, string expected, int color)
                {
                    probe.StandardInput.WriteLine(command);
                    var reply = probe.StandardOutput.ReadLineAsync();
                    Until($"{protocol} decoration {command} commits {expected}", () => {
                        if (!reply.IsCompleted) return false;
                        var mode = reply.GetAwaiter().GetResult();
                        if (mode != expected) throw new Exception($"{protocol} {command} expected {expected}, received {mode}");
                        return frame.Marker(color) == 460;
                    });
                }
                Negotiate("initial", "ServerSide", 0xf783ab);
                Negotiate("request", "ClientSide", 0x27d598);
                Negotiate(protocol == "kde" ? "server" : "unset", "ServerSide", 0xf783ab);
                Negotiate("metadata", "ClientSide", 0x27d598);
                if (protocol == "xdg") {
                    Key("Super_L+Shift_L+r");
                    Negotiate("reload", "ServerSide", 0xf783ab);
                }
                probe.StandardInput.WriteLine("quit");
                if (!probe.WaitForExit(5000) || probe.ExitCode != 0) throw new Exception("Decoration probe failed");
                probe.Dispose();
                probe = null;
            }
            Until("reload resets layer and reevaluates popup", () => frame.SurfaceColors(0xffff00, 0x0000ff));
            layer.StandardInput.Close();
            if (!layer.WaitForExit(5000) || layer.ExitCode != 0) throw new Exception("Layer probe failed");
            layer.Dispose();
            layer = null;
            Until("closing layer and popup clears both shaders", () =>
                frame.Marker(0xffff00) < 0 && frame.Marker(0x0000ff) < 0);
            Until("reload repaints the same client", () => frame.Marker(0x27b653) == start);
            Until("reload restores initial services and retains unchanged child", () =>
                Reaped("failure", 4) && Reaped("never", 3) &&
                Starts("session").Length == 1 && Starts("version").Length == 3 &&
                Starts("original").Length == 2 && !Directory.Exists($"/proc/{replacement}") &&
                Starts("keep").Length == 2 && Directory.Exists($"/proc/{keep}") &&
                Starts("restart").Length == 3 && Starts("live").Length == 1 && Starts("spawn").Length == 1);
            Until("reload restores SVG and initial label", () => frame.Assets(start, assetsRow, false));
            Until("reload restores initial shader uniform", () =>
                frame.Marker(0x00ff00) == start && frame.Marker(0xff00ff) < 0);
            void ClickMoveButton(int y)
            {
                var x = -1;
                Until("locate placement button", () => (x = frame.Marker(0x215482)) >= 0 && frame.Row == y);
                Input("mousemove", (x + 50).ToString(), (y + 12).ToString());
                Input("click", "1");
            }
            ClickMoveButton(assetsRow);
            Until("placement-only button moves the decoration", () =>
                frame.Marker(0x27b653) == start + 32 && frame.Row == top + 48 &&
                frame.Assets(start + 32, assetsRow + 48, false));
            ClickMoveButton(assetsRow + 48);
            Until("same button restores placement after moving", () =>
                frame.Marker(0x27b653) == start && frame.Row == top);
            Input("mousemove", "700", "500");
            Key("Super_L+i");
            Until("scheduled offset retains the signal value at dispatch", () =>
                frame.Marker(0x27b653) - start is > 64 and < 140);
            Key("Super_L+o");
            Until("cancelling the entry channel restores placement", () => frame.Marker(0x27b653) == start);
            Key("Super_L+i");
            Until("rescheduling reads the new offset", () => frame.Marker(0x27b653) == start + 48);
            Key("Super_L+o");
            Until("second cancellation restores placement", () => frame.Marker(0x27b653) == start);
            Slide(socket);
            Until("animation after reload", () => frame.Marker(0x27b653) == start + 64);
            Key("Super_L+F3");
            // Scaling around the center of a 256x256 window shifts each edge by 64.
            int scaled = start + 64 + 64;
            Until("centered half scale after translation", () =>
                frame.Marker(0x27b653) == scaled && frame.Row == top + 64 &&
                frame.Marker(0x00ff00) == scaled && frame.Row == top + 64 + 14);
            Input("mousemove", (scaled + 77).ToString(), (top + 64 + 7).ToString());
            Until("hover on transformed decoration", () => frame.Marker(0x36cbea) == scaled);
            Input("mousedown", "1");
            Until("pressed decoration", () => frame.Marker(0x9e36ea) == scaled);
            Input("mouseup", "1");
            Until("click on transformed decoration after reload", () => frame.Marker(0xe2af13) == scaled);
            Input("mousemove", "700", "500");
            Key("Super_L+F2");
            int pinned = start + 64 + 128;
            Until("right edge fixed with vertical scale restored", () =>
                frame.Marker(0xe2af13) == pinned && frame.Row == top &&
                frame.Marker(0x00ff00) == pinned && frame.Row == top + 28);
            Key("Super_L+F3");
            Until("reset scale preserves translation", () => frame.Marker(0xe2af13) == start + 64 && frame.Row == top);
            second = Start("weston-simple-shm");
            Until("second client overlaps the first", () => frame.Marker(0x4463bf) == start && frame.Marker(0xe2af13) < 0);
            Key("Super_L+F9");
            Until("raise first client", () => frame.Marker(0xe2af13) == start + 64 && frame.Marker(0x4463bf) < 0);
            Key("Super_L+F4");
            Until("half opacity blends both decorations", () => frame.Blended(start + 140, top + 14));
            Key("Super_L+F4");
            Until("reset opacity restores foreground", () => frame.Marker(0xe2af13) == start + 64);
            Key("Super_L+F10");
            Until("lower first client", () => frame.Marker(0x4463bf) == start && frame.Marker(0xe2af13) < 0);
            Activate("main", "work");
            Until("workspace activation after reload hides both clients", () =>
                frame.Marker(0x4463bf) < 0 && frame.Marker(0xe2af13) < 0 && frame.Marker(0x00ff00) < 0);
            Activate("work", "main");
            Until("returning to main preserves stacking", () => frame.Marker(0x4463bf) == start && frame.Marker(0xe2af13) < 0);
            Key("Super_L+F9");
            Until("raise the first client for the reload binding check", () => frame.Marker(0xe2af13) == start + 64);
            try {
                Input("mousemove", (start + 192).ToString(), (top + 128).ToString());
                Input("keydown", "Super_L");
                Input("click", "4");
                Until("reload restores the original wheel binding", () => frame.Marker(0xad4263) == start + 64);
            } finally {
                Input("keyup", "Super_L");
                Input("mousemove", "700", "500");
            }
            Key("Super_L+d");
            // The titlebar can move vertically when the decoration insets change.
            // Its 18px close button is centered just before the 20px right padding.
            int closeX = start + 64 + 256 - 20 - 9;
            int closeY = -1;
            Until("default titlebar and close button", () =>
                (closeY = frame.DefaultCloseRow(closeX, top)) >= 0);
            Input("mousemove", closeX.ToString(), closeY.ToString());
            Until("default close button hovered", () => frame.ButtonColor(closeX, closeY, 0xb32626));
            // Close is sent on press. Hold only our test client so it cannot
            // destroy its surface before the compositor paints the pressed state.
            void SignalClient(string signal)
            {
                using var command = Process.Start("kill", [signal, client.Id.ToString()])!;
                command.WaitForExit();
                if (command.ExitCode != 0) throw new Exception($"Cannot send {signal} to the test client");
            }
            SignalClient("-STOP");
            try {
                Input("mousedown", "1");
                Until("default close button pressed", () => frame.ButtonColor(closeX, closeY, 0xd63b3b));
            } finally {
                SignalClient("-CONT");
                Input("mouseup", "1");
            }
            if (!client.WaitForExit(10000) || client.ExitCode != 0)
                throw new Exception("Default close button did not close the primary client");
            client.Dispose();
            client = null;
            Input("mousemove", "700", "500");
            Until("default close button reveals the second client", () => frame.Marker(0x4463bf) == start);
            Key("Super_L+Shift_L+q");
            if (!wm.WaitForExit(10000) || wm.ExitCode != 0 || File.Exists(socket))
                throw new Exception("Compositor shutdown or IPC cleanup failed");
            Console.WriteLine("PASS compositor shutdown and IPC cleanup");

            // Boot the public configuration unmodified. Use a real Wayland client
            // as the terminal so this also checks process launch and its environment.
            if (!second.WaitForExit(5000)) throw new Exception("Previous client did not disconnect");
            second.Dispose();
            second = null;
            wm.Dispose();
            wm = null;
            env.Remove("WAYLAND_DISPLAY");
            var terminal = Path.Combine(dir, "terminal");
            File.WriteAllText(terminal, "#!/bin/sh\nweston-simple-shm && touch \"$HOME/terminal-closed\"\n");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(terminal, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            env["TERMINAL"] = terminal;
            wm = Start(Path.Combine(root, "target/debug/ShojiWM-dotnet"), "--log-off",
                "--decoration-runtime", Dll("ShojiWM.Runtime"), "--config", Dll("ShojiWM.Desktop"));
            Until("desktop Wayland display", () => Wayland() is not null);
            env["WAYLAND_DISPLAY"] = Wayland()!;
            bool Decorated() => frame.Marker(0x1f2430) >= 0 || frame.Marker(0x2a2f3a) >= 0;
            Until("desktop starts empty", () => !Decorated() && frame.Marker(0x4463bf) < 0);
            Activate("1", "2", 4);
            Input("search", "--sync", "--onlyvisible", "--name", "^Smithay$", "windowfocus", "--sync");
            Key("Super_L+Return");
            Until("desktop launches and focuses the configured terminal on workspace 2", () => frame.Marker(0x1f2430) >= 0);
            Key("Super_L+1");
            Until("desktop workspace shortcut hides the terminal", () => !Decorated());
            Activate("1", "2", 4);
            Until("desktop external workspace activation restores the terminal", Decorated);
            Key("Super_L+Shift_L+3");
            Until("desktop moves the terminal off workspace 2", () => !Decorated());
            Key("Super_L+3");
            Until("desktop workspace 3 contains the moved terminal", Decorated);
            Key("Super_L+w");
            Until("desktop closes the focused terminal", () => File.Exists(Path.Combine(dir, "terminal-closed")));
            // Upstream winit skips empty scenes. Supply a transparent layer to
            // verify that the closed window is absent from the next painted frame.
            layer = Start(layerPath);
            Until("desktop repaints without the closed window when a layer appears", () => !Decorated());
            layer.StandardInput.Close();
            if (!layer.WaitForExit(5000) || layer.ExitCode != 0) throw new Exception("Desktop layer probe failed");
            layer.Dispose();
            layer = null;
            Key("Super_L+Shift_L+q");
            if (!wm.WaitForExit(10000) || wm.ExitCode != 0)
                throw new Exception("Desktop shutdown failed");
            Console.WriteLine("PASS desktop shutdown");
        } finally {
            foreach (var process in new[] { layer, probe, second, client, wm, x }) {
                if (process is null) continue;
                if (!process.HasExited) {
                    using var stop = Process.Start("kill", ["-TERM", process.Id.ToString()]);
                    stop?.WaitForExit();
                    if (!process.WaitForExit(3000)) process.Kill(entireProcessTree: true);
                }
                if (process != x) process.Dispose();
            }
        }
    }

    private static void Slide(string path)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) {
            ReceiveTimeout = 5000, SendTimeout = 5000,
        };
        socket.Connect(new UnixDomainSocketEndPoint(path));
        using var stream = new NetworkStream(socket);
        stream.Write("{\"method\":\"slide\",\"id\":1}\n"u8);
        using var reader = new StreamReader(stream);
        var response = reader.ReadLine() ?? throw new EndOfStreamException("IPC closed");
        using var json = JsonDocument.Parse(response);
        if (!json.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.True)
            throw new Exception($"IPC failed: {response}");
    }

    // Xvfb exposes a live XWD file. Read only the private display we started.
    private sealed class Frame : IDisposable
    {
        private readonly FileStream file;
        private readonly byte[] pixels = new byte[1600 * 1000 * 4];
        private readonly long offset;

        internal Frame(string path)
        {
            file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[100];
            file.ReadExactly(header);
            int Field(int i) => BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(i * 4));
            if (Field(1) != 7 || Field(4) != 1600 || Field(5) != 1000 || Field(7) != 0 ||
                Field(11) != 32 || Field(12) != 6400 || Field(14) != 0xff0000)
                throw new Exception("Expected a little-endian 32-bit XWD framebuffer");
            offset = Field(0) + 12L * Field(19);
        }

        internal int Row { get; private set; }

        private void Read()
        {
            file.Position = offset;
            file.ReadExactly(pixels);
        }

        private int Rgb(int x, int y) =>
            BinaryPrimitives.ReadInt32LittleEndian(pixels.AsSpan(y * 6400 + x * 4)) & 0xffffff;

        internal bool Assets(int x, int y, bool highlighted, bool hidden = false)
        {
            Read();
            int Pixel(int dx, int dy) => Rgb(x + dx, y + dy);
            if (Pixel(12, 12) != (highlighted ? 0xed8721 : 0x6bcdef)) return false;
            // Distinguish one M from four without matching an exact font bitmap.
            int rightmost = -1;
            for (int row = 0; row < 24; row++)
                for (int column = 24; column < 140; column++)
                    if ((Pixel(column, row) & 0xc0c0c0) == 0xc0c0c0)
                        rightmost = Math.Max(rightmost, column);
            if (hidden) return rightmost == -1;
            return highlighted ? rightmost >= 54 : rightmost is >= 24 and < 54;
        }

        internal bool Blended(int x, int y)
        {
            Read();
            int index = y * 6400 + x * 4;
            // Average the foreground #e2af13 and background #4463bf in BGR order.
            return Math.Abs(pixels[index] - 105) <= 1 && Math.Abs(pixels[index + 1] - 137) <= 1
                && Math.Abs(pixels[index + 2] - 147) <= 1;
        }

        internal bool SurfaceColors(int bar, int popup)
        {
            // Compare both surfaces in one frame, even if the decoration uses the same colors.
            Read();
            for (int x = 700; x < 800; x++) {
                if (Rgb(x, 10) != bar || Rgb(x, 50) != popup) return false;
            }
            return true;
        }

        internal int DefaultCloseRow(int x, int top)
        {
            Read();
            int run = 0;
            for (int y = top; y < top + 64; y++) {
                // Require the button fill and adjacent titlebar padding in one frame.
                bool inside = Rgb(x, y) == 0x8a1c1c && Rgb(x + 14, y) is 0x1f2430 or 0x2a2f3a;
                run = inside ? run + 1 : 0;
                if (run == 12) return y - 5;
            }
            return -1;
        }

        internal bool ButtonColor(int x, int y, int color)
        {
            Read();
            int matching = 0;
            // Sample an area inside the small button, since the cursor can cover its center.
            for (int row = y - 4; row <= y + 4; row++)
                for (int column = x - 4; column <= x + 4; column++)
                    if (Rgb(column, row) == color && ++matching >= 12) return true;
            return false;
        }

        internal int Marker(int color)
        {
            Read();
            // Require a solid run to exclude incidental colors in client content.
            int run = 0;
            for (int i = 0; i < pixels.Length; i += 4) {
                int rgb = BinaryPrimitives.ReadInt32LittleEndian(pixels.AsSpan(i)) & 0xffffff;
                if (i % 6400 == 0) run = 0;
                run = rgb == color ? run + 1 : 0;
                if (run == 100) {
                    Row = i / 6400;
                    return i / 4 % 1600 - 99;
                }
            }
            return -1;
        }

        public void Dispose() => file.Dispose();
    }
}
