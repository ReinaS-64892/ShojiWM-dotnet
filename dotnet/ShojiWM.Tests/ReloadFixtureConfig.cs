using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using ShojiWM;

internal sealed record SavedState(int Generation, string Name);

[JsonSerializable(typeof(SavedState))]
internal partial class ReloadJsonContext : JsonSerializerContext;

// Loaded into a collectible ALC by the tests (the executable entry point is
// never run there). Its resources deliberately root it until DisposeAsync.
public sealed class ReloadFixtureConfig : IWindowConfig, IAsyncDisposable
{
    public ShojiWM.Wire.RuntimeDebugConfigUpdate? DebugConfig => text == "environment" ? null : new()
    {
        FpsCounter = text == "after", Profile = false,
    };
    // Native-host tests use per-staging files: CoreCLR maintains its own
    // environment cache, so Rust setenv after CLR initialization is unsuitable.
    private static string? Setting(string key, string variable)
    {
        var path = Path.Combine(Path.GetDirectoryName(typeof(ReloadFixtureConfig).Assembly.Location)!, "fixture-settings.json");
        if (!File.Exists(path)) return Environment.GetEnvironmentVariable(variable);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty(key, out var value)
            ? value.GetString() : Environment.GetEnvironmentVariable(variable);
    }

    private readonly string? threadMarker = Setting("threadMarker", "SHOJI_TEST_THREAD_MARKER");
    private readonly string text = Setting("text", "SHOJI_TEST_CONFIG_TEXT") ?? "original";
    private readonly string? marker = Setting("marker", "SHOJI_TEST_CONFIG_MARKER");
    private readonly string? failure = Setting("failure", "SHOJI_TEST_CONFIG_FAILURE");
    private readonly CancellationTokenSource cancellation = new();
    private Task? task;
    private Thread? thread;
    private Timer? timer;
    private GCHandle handle;
    private bool subscribed;

    private void Trace(string operation)
    {
        if (threadMarker is not null) File.AppendAllText(threadMarker, $"{operation}:{Environment.CurrentManagedThreadId}\n");
    }

    public ReloadFixtureConfig()
    {
        Trace("constructor");
        if (failure == "constructor") throw new InvalidOperationException("fixture constructor failure");
    }

    private IReadOnlySignal<string>? counterLabel;
    private IReadOnlySignal<float>? counterOpacity;
    private ISignal<int>? blurRadius;
    private ISignal<float>? pointerOpacity;
    private ISignals? signals;
    private readonly AnimationVariable fade = new("fade");
    private ILayers? layers;
    private WaylandWindow? lastWindow;
    private IProcesses? processes;

    public ShojiWM.Wire.WindowDecorationModeSnapshot DecorationPolicy(
        ShojiWM.Wire.WaylandWindowSnapshot window, ShojiWM.Wire.WindowDecorationPolicyContextSnapshot context)
    {
        if (window.Title == "invalid policy") return (ShojiWM.Wire.WindowDecorationModeSnapshot)99;
        return text == "initial" && window.AppId == "kitty" && context.CanNegotiate &&
            context.Protocol == ShojiWM.Wire.WindowDecorationProtocolSnapshot.XdgDecorationV1 &&
            context.Reason == ShojiWM.Wire.WindowDecorationPolicyReasonSnapshot.ClientRequest
            ? context.ClientPreference ?? ShojiWM.Wire.WindowDecorationModeSnapshot.Server
            : ShojiWM.Wire.WindowDecorationModeSnapshot.Server;
    }

    public void Configure(IConfigBuilder config)
    {
        if (Setting("ipc", "SHOJI_TEST_IPC") is { } path) {
            var server = config.CreateIpcServer(path);
            if (failure == "ipc") config.CreateIpcServer(path + ".occupied");
            server.HandleAsync("pending", async (_, _, token) => {
                using var registration = token.Register(() => Trace("ipc-cancel"));
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });
            server.Handle("generation", (_, _) => throw new Exception("replaced IPC handler"));
            server.Handle("generation", (_, _) => System.Text.Json.JsonSerializer.SerializeToElement(text));
            server.Handle("fail", (_, _) => throw new Exception("IPC failure"));
            server.Handle("notify", (args, client) => {
                client.Send("private", args);
                server.Broadcast("all", args);
                return null;
            });
            server.HandleAsync("echo", async (args, _, token) => {
                await Task.Delay(5, token);
                Trace("ipc");
                config.Env.Set("SHOJI_TEST_IPC_ECHO", args!.Value.GetString()!);
                return args;
            });
        }
        processes = config.Process;
        if (text == "rejected") config.Env.Set("SHOJI_TEST_SHARED", "rejected");
        if (text == "rejected") config.Process.Spawn(ProcessSpec.Exec("must-not-escape"));
        if (failure == "pointer") config.Pointer.BindWindowMoveModifier("Meta+Super");
        if (failure == "size") config.Cursor.Configure("test", 513);
        if (failure == "key") config.Key.Bind("invalid", "Super", () => { });
        if (text is "initial" or "rejected") {
            var active = "main";
            config.Workspace.Configure(() => [
                new WorkspaceGroup("desk", ["DP-1", "DP-2"], [
                    new Workspace("main", "Main") { Coordinates = [0, 0], Active = active == "main" },
                    new Workspace("作業", "Work") { Coordinates = [1, 0], Active = active == "作業", Urgent = true, Hidden = true }
                ])
            ]);
            config.Workspace.Activated += activation => {
                Trace("workspace");
                if (activation.GroupId is not null and not "desk") return;
                active = activation.WorkspaceId;
                config.Workspace.Reconfigure();
                lastWindow?.Focus();
            };
        }
        if (text == "environment") {
            config.Output.Configure(ctx => new Dictionary<string, OutputConfig?> {
                ["test"] = new OutputConfig.Extend {
                    Resolution = OutputResolution.Exact(2560, 1440, 144),
                    Position = OutputPosition.At(-1280, 0), Scale = 1.25,
                    Transform = ShojiWM.Wire.RuntimeOutputTransform.Rotate90,
                    Subpixel = ShojiWM.Wire.RuntimeOutputSubpixel.HorizontalRgb
                },
                ["spare"] = new OutputConfig.Extend { Resolution = OutputResolution.Best, Position = OutputPosition.Auto },
                ["mirror"] = new OutputConfig.Mirror("test"),
                ["disabled"] = new OutputConfig.Disabled(),
                ["reset"] = null,
                ["second"] = ctx.Outputs.Count > 1 ? new OutputConfig.Extend() : null,
            });
            config.Output.Changed += change => config.Env.Set("OUTPUT_EVENT",
                $"{change.Added.Count}/{change.Changed.Count}/{change.Removed.Count}");
            config.Input.Configure(devices => new() {
                Global = new() {
                    Keyboard = new() { Layout = "jp", RepeatRate = 31, RepeatDelay = 320 },
                    Pointer = new() { NaturalScroll = true, MotionSpace = ShojiWM.Wire.RuntimeInputMotionSpace.Physical },
                    Touchpad = new() { TapToClick = true, ScrollFactor = 1.25 }
                },
                Device = new() {
                    ["keyboard"] = devices.ContainsKey("keyboard") ? new() { Keyboard = new() { Layout = "us" } } : null
                }
            });
            config.Input.Changed += change => config.Env.Set("INPUT_EVENT",
                $"{change.Added.Count}/{change.Changed.Count}/{change.Removed.Count}");
            config.Input.LayoutChanged += layout => {
                config.Env.Set("LAYOUT_EVENT", $"{layout.Index}/{layout.Name}");
                lastWindow?.Focus();
            };
        }
        if (text == "initial") {
            config.Env.Set("SHOJI_TEST_SHARED", "設定");
            config.Env.Unset("SHOJI_TEST_REMOVED");
            config.Env.Publish();
            config.Events.WindowMove += (window, move) => {
                if (move.Modifiers.Shift && move.Delta.X == 3.5 && move.OutputName == "画面") window.Focus();
            };
            config.Events.WindowResize += (window, resize) => {
                if (resize.Edges.Top && resize.CurrentRect.Width == 800 && resize.Timestamp == 21) window.Close();
            };
            config.Events.WindowMaximizeRequest += (window, request) => {
                if (request.Maximized) window.Maximize(); else window.Unmaximize();
            };
            config.Events.WindowMinimizeRequest += (window, request) => {
                if (request.Minimized) window.Minimize();
            };
            config.Events.WindowFullscreenRequest += (window, request) => {
                if (request.Fullscreen && request.OutputName == "画面") window.Fullscreen(); else window.Unfullscreen();
            };
            config.Events.WindowActivateRequest += (window, request) => {
                if (request.Source == ShojiWM.Wire.WindowActivateRequestSourceSnapshot.XdgActivation)
                    window.Focus();
            };
            layers = config.Layer;
            config.Events.CreateLayer += layer => {
                if (layer.Id == "animated")
                    config.Layer.Animation(layer).Start(fade, new() { Duration = 50, To = 10, Repeat = AnimationRepeatMode.PingPong });
            };
            config.Events.Open += window => {
                Trace("open-" + window.Id);
                if (window.Id == "transform") {
                    var t = window.Animation.Signal(fade);
                    var scale = config.Signals.Computed(() => .5 + t.Value * .5);
                    window.Transform = new() {
                        TranslateX = -5, Signals = new() { Opacity = t, ScaleX = scale, ScaleY = scale },
                    };
                    window.Animation.Start(fade, new() { Duration = 100 });
                }
                if (window.Id == "animated") window.Animation.Start(fade, new() { Duration = 100, To = 100 });
            };
            config.Events.InitialConfigure += window => Trace("initial-" + window.Id);
            config.Events.FirstCommit += window => Trace("first-" + window.Id);
            config.Events.Focus += (window, focused) => Trace($"focus-{window.Id}-{focused}");
            config.Events.StartClose += window => {
                Trace("closing-" + window.Id);
                if (window.Id != "2") return;
                window.SetCloseAnimationDuration(150);
                window.CancelAnimation("入場");
                window.ScheduleAnimation(new() {
                    Rect = new() { To = new() { X = 0, Y = 0, Width = 320, Height = 200 }, Duration = 120.7 },
                    Offset = new() { From = new() { X = 1, Y = 2 }, To = new() { X = -4, Y = 8 }, Duration = 0 },
                    Opacity = new() { From = 1, To = 0, Duration = 150, Easing = AnimationEasing.CubicBezier(.1, .2, .3, .4) },
                });
            };
            config.Events.Close += window => {
                Trace("closed-" + window.Id);
                config.Env.Set("CLOSED", window.Id);
            };
            signals = config.Signals;
            pointerOpacity = config.Signals.Create(1f);
            void OnMove(ShojiWM.Wire.PointerMoveEventSnapshot motion)
            {
                if (motion.Target.WindowId == "1" && motion.Modifiers.Logo && motion.Delta.Y == -0.5
                    && motion.Position.X == 4 && motion.OutputName == "画面" && motion.Timestamp == 123)
                    lastWindow?.Focus();
                pointerOpacity.Value = .8f;
                config.Events.PointerMove -= OnMove;
                if (motion.Timestamp == 0) throw new Exception("abort pointer change");
            }
            config.Events.PointerMove += OnMove;
            config.Events.GestureSwipe += swipe => {
                if (swipe is { Fingers: 3, TotalX: 17, VelocityY: -3, Position: null }) lastWindow?.Close();
            };
            config.Events.PointerMoveAsync += async motion => {
                Trace("move-start");
                for (var i = 0; i < 500 && !File.Exists(threadMarker + ".release"); i++)
                    await Task.Delay(10);
                Trace("move-end");
                pointerOpacity.Value = .6f;
                config.Env.Set("TARGET", motion.Target.LayerId ?? "none");
            };
            config.Events.PointerMoveAsync += motion => {
                if (config.Env.Get("TARGET") == "layer-1") lastWindow?.Focus();
                return ValueTask.CompletedTask;
            };
            config.Events.GestureSwipeAsync += async swipe => {
                await Task.Yield();
                Trace("swipe");
                if (swipe.Phase == ShojiWM.Wire.GestureSwipePhaseSnapshot.End) lastWindow?.Close();
            };
            config.Cursor.Configure("  test  ", 32);
            config.Pointer.BindWindowMoveModifier(" Super + + Shift ");
            config.Pointer.BindWindowResizeModifier("Alt");
            config.Key.Bind("操作", "Alt+F1", () => throw new Exception("replaced binding"));
            blurRadius = config.Signals.Create(4);
            config.Key.Bind("操作", " Super + F2 ", () => {
                blurRadius.Update(radius => radius + 1);
                Trace("key");
                lastWindow?.Focus();
            });
            var count = config.Signals.Create(0);
            counterOpacity = config.Signals.Computed(() => count.Value == 1 ? .5f : 1f);
            counterLabel = config.Signals.Computed(() => $"count={count.Value}");
            config.Key.Bind("tap", "Super", () => {
                count.Update(value => value + 1);
                IPoll? other = null;
                config.Scheduler.CreatePoll(10.8, poll => {
                    Trace("poll");
                    count.Value = 2;
                    other!.Cancel();
                    lastWindow?.Focus();
                    config.Env.Set("CLOCK", poll.NowMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    poll.Cancel();
                    config.Scheduler.CreatePoll(50, _ => lastWindow?.Close(), invalidateRuntime: false);
                });
                other = config.Scheduler.CreatePoll(10, _ => throw new Exception("cancelled poll ran"));
                config.Env.Set("REGISTERED_AT", other.NowMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }, KeyPhase.Release);
            config.Key.Bind("wheel", "Super+WheelScrollUp", () => {
                config.Env.Set("SHOJI_TEST_SHARED", "wheel");
                config.Cursor.Reload();
                config.Pointer.BindWindowResizeModifier("Ctrl");
                config.Process.Service("daemon", ProcessSpec.Exec("updated") with { WorkingDirectory = "missing/../work" },
                    RestartPolicy.Never);
                config.Process.Once("extra", ProcessSpec.Exec("extra"));
                config.Process.Spawn(ProcessSpec.Exec("terminal", "two words") with { WorkingDirectory = "work" });
            });
            config.Process.Once("session", ProcessSpec.Exec("old"));
            config.Process.Once("session", ProcessSpec.Exec("once", "日本語") with {
                WorkingDirectory = "subdir",
                Environment = new Dictionary<string, string> { ["DEMO"] = "値" }
            }, RunPolicy.OncePerConfigVersion);
            config.Process.Service("daemon", ProcessSpec.Shell("printf test"), RestartPolicy.OnFailure, ReloadPolicy.AlwaysRestart);
            config.Process.Spawn(ProcessSpec.Exec("startup"));
        }
        if (text == "after") config.Key.Bind("new", "Super+F3", () => {
            config.Debug.Profile = true;
            lastWindow?.Close();
            config.Key.Bind("new", " Super + WheelScrollDown ", () => {
                config.Key.Unbind("new");
                config.Key.Unbind("bad");
                config.Debug.FpsCounter = false;
                if (!config.Debug.Profile) throw new Exception("profile was not restored");
                lastWindow?.Focus();
            });
            config.Key.Bind("bad", "Alt+F4", () => {
                config.Key.Unbind("new");
                config.Debug.Profile = false;
                config.Key.Bind("invalid", "Super", () => { });
            });
        });
    }

    private SavedState saved = new(0, "初回");
    private string? savedCount;

    public void OnPersist(RuntimePersistEvent state)
    {
        Trace("persist");
        if (counterLabel is not null) state.Persist("counter", counterLabel.Peek());
        if (failure == "reflection") state.Persist("unsafe", saved);
        state.Persist("fixture", new SavedState(saved.Generation + 1, text), ReloadJsonContext.Default.SavedState);
        state.Persist("value", -1);
        state.Persist("value", saved.Generation + 1);
        state.Persist<string?>("null", null);
        state.Persist("removed", true);
        state.Delete("removed");
        if (failure == "persist") throw new InvalidOperationException("fixture persist failure");
    }

    public void OnEnable(RuntimeEnableEvent state)
    {
        if (state.Has("removed")) throw new InvalidOperationException("deleted key");
        if (state.IsReloading && state.Has("fixture")) {
            Trace("restore");
            savedCount = state.Restore<string>("counter");
            saved = state.Restore("fixture", ReloadJsonContext.Default.SavedState)!;
            if (state.Restore<int>("value") != saved.Generation || !state.Has("null") ||
                state.Restore<string>("null") is not null || state.Has("absent"))
                throw new InvalidOperationException("invalid reload state");
        }
        if (failure == "restore") throw new InvalidOperationException("fixture restore failure");
        Trace("enable");
        handle = GCHandle.Alloc(this);
        AppDomain.CurrentDomain.ProcessExit += ProcessExit;
        subscribed = true;
        timer = new Timer(_ => GC.KeepAlive(this), null, 10, 10);
        thread = new Thread(() => { cancellation.Token.WaitHandle.WaitOne(); GC.KeepAlive(this); });
        thread.Start();
        task = RunAsync();
        if (failure == "enable") throw new InvalidOperationException("fixture enable failure");
    }

    private async Task RunAsync()
    {
        try { await Task.Delay(Timeout.Infinite, cancellation.Token); }
        catch (OperationCanceledException) { }
        GC.KeepAlive(this);
    }

    private void ProcessExit(object? sender, EventArgs args) => GC.KeepAlive(this);
    public void OnDisable(string reason)
    {
        Trace("disable");
        if (marker is not null) File.AppendAllText(marker, $"disable:{text}:{reason}\n");
        if (failure == "disable") throw new InvalidOperationException("fixture disable failure");
    }

    public CompiledEffect? BackgroundEffect => failure == "background"
        ? new() { Pipeline = [EffectStage.Blend(EffectInput.Backdrop(), "invalid")] }
        : text == "initial" ? new() { CapturePadding = 7, Pipeline = [EffectStage.Noise(.1f)] } : null;

    public WindowEffects? EvaluateLayerEffects(ShojiWM.Wire.WaylandLayerSnapshot layer)
    {
        if (layer.Id == "animated")
            return new() { Behind = new() { Effect = new() {
                Pipeline = [EffectStage.DualKawaseBlur((int)layers!.Animation(layer).Signal(fade).Value + 1)],
            } } };
        if (layer.Id == "mirror") {
            var source = layers!.Signals(layers.Current["source"]);
            return new() { Behind = new() { Effect = new() {
                Pipeline = [EffectStage.DualKawaseBlur(3 + source.PositionY.Value)],
            } } };
        }
        if (layer.Id == "other") throw new Exception("wrong output");
        if (layer.Id == "invalid") return new() { Replace = new() {
            Effect = new() { Input = EffectInput.Window(), Pipeline = [EffectStage.Noise()] },
        } };
        if (layer.Namespace != "パネル" || layer.Layer != ShojiWM.Wire.LayerKindSnapshot.Top ||
            layer.ExclusiveZone is not { Mode: LayerZoneMode.Exclusive, Size: 30 } ||
            layer.ExclusiveEdge != ShojiWM.Wire.LayerEdgeSnapshot.Top || !layer.Anchor.Top ||
            layer.Position.X != -1 || layer.Margin.Left != 2 || layer.DesiredSize.Height != 30 ||
            layer.KeyboardInteractivity != ShojiWM.Wire.KeyboardInteractivitySnapshot.OnDemand) return null;
        return new() { Behind = new() {
            Region = "blur-region", Effect = new() { Pipeline = [EffectStage.DualKawaseBlur(blurRadius?.Value)] },
        } };
    }

    public WindowEffects? EvaluatePopupEffects(ShojiWM.Wire.WaylandPopupSnapshot popup)
    {
        if (popup.Id == "skip") throw new Exception("wrong output");
        if (popup.ParentKind != ShojiWM.Wire.PopupParentKindSnapshot.Layer || popup.ParentId != "bar") return null;
        return new() { Replace = new() {
            Outsets = 4, Effect = new() {
                Input = popup.Id == "invalid" ? EffectInput.Layer() : EffectInput.Popup(),
                Pipeline = [EffectStage.Noise()],
            },
        } };
    }

    public OpaqueRegionPolicy? WindowOpaqueRegion(WaylandWindow window) =>
        window.Id == "transform" && window.Animation.Signal(fade).Value < 1 ? OpaqueRegionPolicy.Ignore : null;

    public OpaqueRegionPolicy? PopupOpaqueRegion(ShojiWM.Wire.WaylandPopupSnapshot popup) =>
        popup.Id == "popup" ? OpaqueRegionPolicy.Ignore : null;

    public WindowEffects? EvaluateWindowEffects(WaylandWindow window)
    {
        if (window.Title.StartsWith("shader-", StringComparison.Ordinal) ||
            window.Title.StartsWith("effect-only-", StringComparison.Ordinal)) {
            var level = window.Signals.Title.Map(title => title.EndsWith("-bright", StringComparison.Ordinal) ? .8f : .4f);
            return new() { Behind = new() {
                Outsets = window.Title == "effect-only-expanded" ? 2 : 0,
                Effect = new() { Pipeline = [EffectStage.FromShader(new() {
                    Path = "background.glsl",
                    Uniforms = [window.Title == "shader-resized" ? ShaderUniform.Vector("level", 2, level.Map(x => new[] { x, x }))
                        : ShaderUniform.Value("level", level)],
                })] },
            } };
        }
        if (window.Id == "5" && !window.IsFocused)
            return new() { Behind = new() { Effect = new() { Pipeline = [EffectStage.DualKawaseBlur()] } } };
        if (failure == "effect")
            return new() { Replace = new() { Effect = new() { Pipeline = [EffectStage.Blend(EffectInput.Window(), "invalid")] } } };
        if (text != "initial" || window.Id != "1" || window.Title == "patch-label") return null;
        var effect = new CompiledEffect {
            Input = EffectInput.Window("root-surface"), Pipeline = [EffectStage.DualKawaseBlur()],
        };
        return new() {
            Behind = new() { Effect = effect, Outsets = 6 },
            InFront = new() { Effect = effect, Outsets = new() { Left = 3, Top = -1 } },
            BehindRootSurface = new() { Effect = effect },
            Replace = new() { Effect = effect },
            ReplaceSubsurfaces = new() { Effect = effect },
            BehindSubsurfaces = new() { Effect = effect },
        };
    }

    private readonly WindowStateKey<int> handlerPosition = new("handler-position", 0);

    public object? WindowRenderInputs(WaylandWindow window, RenderContext context) =>
        window.Title == "move-button" ? window.Title :
        window.Title is "shader-dim" or "shader-bright" or "shader-resized" or "shader-padding" or "shader-dirty" ? "shader" :
        window.Id switch { "5" => window.Title, "6" or "animated" or "transform" => true, _ => null };

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        Trace("render");
        if (window.Id == "recipient") {
            lastWindow = window;
            return new ClientWindow();
        }
        if (window.Id == "preconfigure") return new WindowBorder { Children = [
            new Component(hooks => {
                var changes = hooks.UseState((Count: 0, Title: window.Snapshot.Title));
                if (!context.IsPreview) {
                    window.Focus();
                    lastWindow!.Minimize();
                }
                hooks.UseEffect(() => {
                    window.Focus();
                    lastWindow!.Maximize();
                    var subscription = window.Signals.Title.Subscribe(() => changes.Value = (changes.Value.Count + 1, window.Title));
                    return () => {
                        subscription.Dispose();
                        Trace("preconfigure-cleanup");
                    };
                });
                return new Label { Text = $"changes={changes.Value.Count}/{changes.Value.Title}" };
            }),
            new ClientWindow(),
        ] };
        if (window.Id == "transform") return new WindowBorder { Children = [new ClientWindow()] };
        if (window.Id == "animated")
            return new WindowBorder { Children = [
                new Label(signals!.Computed(() => window.Animation.Signal(fade).Value.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                new ClientWindow(),
            ] };
        if (window.Snapshot.Title == "reload-state")
            return new WindowBorder { Children = [
                new Label { Text = $"{saved.Generation}/{saved.Name}{savedCount}" }, new ClientWindow(),
            ] };
        if (context.IsPreview) processes?.Spawn(ProcessSpec.Exec("preview"));
        if (failure == "tree") return new WindowBorder();
        if (failure == "render") throw new InvalidOperationException("fixture render failure");
        if (window.Snapshot.Title == "default-composition") return DefaultWindowComposition.Render(window);
        if (window.Snapshot.Title == "move-button") {
            var step = window.State(handlerPosition);
            return new ManagedWindow {
                Signals = new() { ZIndex = step },
                Transform = new() { Signals = new() { TranslateX = step.Map(n => n * 12d) } },
                Children = [new Box { Children = [
                    new Button { OnClick = () => { step.Value++; window.Focus(); } },
                    new ClientWindow(),
                ] }],
            };
        }
        if (window.Snapshot.Title.StartsWith("buttons-", StringComparison.Ordinal)) {
            var button = new Button {
                Id = "focus", Key = "先頭", OnClick = window.Focus,
                OnHoverChange = hovered => { if (hovered) window.Maximize(); else window.Unmaximize(); },
                OnActiveChange = active => { if (active) window.Fullscreen(); else window.Unfullscreen(); },
            };
            var other = new Button { Key = "other", OnClick = window.Close };
            return new Fragment { Children = window.Snapshot.Title == "buttons-first"
                ? [button, other, new ClientWindow()] : [other, button, new ClientWindow()] };
        }
        if (window.Snapshot.Title == "image-fixture")
            return new WindowBorder { Children = [
                new AppIcon { Id = "app", Style = new() { Width = 16, Height = 16 } },
                new Image { Src = "画像.png" },
                new Image { Src = "cover.png", Fit = ImageFit.Cover },
                new Image { Src = "fill.png", Fit = ImageFit.Fill },
                new Label { Text = window.Icon?.Name ?? "missing", Style = new() { FontWeight = "semibold" } },
                new Label { Text = window.Title, Style = new() { FontWeight = 550 } },
                new ClientWindow(),
            ] };
        if (window.Snapshot.Title.StartsWith("shader-", StringComparison.Ordinal)) {
            var state = new StateTexture { Name = "history", Format = "rgba16f", Scale = .5f };
            var intensity = window.Signals.Title.Map(title => title == "shader-bright" ? .8f : .4f);
            return new ShaderEffect {
                Shader = new() {
                    Input = EffectInput.FromShader(new() {
                        Path = "./fx/../source.glsl",
                        Textures = [new() { Name = "mask", Input = EffectInput.Image("textures/mask.png") }],
                        Uniforms = [ShaderUniform.Value("level", intensity)],
                    }),
                    PreserveAlpha = true, Refresh = EffectRefresh.Manual, ManualBase = EffectRefresh.Damage,
                    CapturePaddingSignal = window.Signals.Title.Map(t => t is "shader-padding" or "shader-dirty" ? 12 : 8),
                    DamagePaddingSignal = window.Signals.Title.Map(t => t is "shader-padding" or "shader-dirty" ? 6 : 3),
                    DirtyWhenSignal = window.Signals.Title.Map(t => t == "shader-dirty"),
                    Pipeline = [
                        EffectStage.DualKawaseBlur(10, 3),
                        EffectStage.RenderTo(state, new() { Pipeline = [EffectStage.Noise()] }, [EffectInput.Window()]),
                        EffectStage.Save("blurred"),
                        EffectStage.FromShader(new() {
                            Path = "glass.glsl",
                            Uniforms = [
                                ShaderUniform.Vector("tint", 4, intensity.Map(x => new[] { x, .1f, .2f, 1f })),
                                ShaderUniform.Array("points", 2, window.Signals.Title.Map(title => title is "shader-resized" or "shader-padding" or "shader-dirty"
                                    ? new float[] { 1, 2 } : new float[] { 1, 2, 3, 4 })),
                            ],
                            Textures = [new() { Name = "previous", Input = EffectInput.FromState(state) }],
                        }),
                        EffectStage.Blend(EffectInput.Named("blurred"), "screen", .5f),
                        EffectStage.Unit(new() { Pipeline = [EffectStage.Noise(.05f)] }),
                    ],
                },
                Children = [new ClientWindow()],
            };
        }
        if (window.Snapshot.Title == "reject-native-render")
            return new WindowBorder { Children = [
                new Label { Text = "rejected", Style = new() { FontWeight = "invalid" } },
                new ClientWindow(), new Button { OnClick = window.Focus }
            ] };
        if (window.Id == "6") {
            Trace("opacity-root");
            return new ManagedWindow {
                Signals = new() { Opacity = counterOpacity, Interactive = window.Signals.IsFocused },
                Children = [new WindowBorder { Children = [new Label(window.Signals.Title), new ClientWindow()] }],
            };
        }
        if (!context.IsPreview) lastWindow = window;
        var label = text == "environment" ? $"displays:{context.Displays.Count};inputs:{context.Inputs.Count}" : text;
        if (counterLabel is not null) {
            if (window.Id == "5") Trace("counter-root");
            if (window.Id == "5") return new WindowBorder { Children = [
                new Box { ReactiveChildren = new(() => {
                    Trace("counter-label");
                    return [new Label { Text = counterLabel.Value }];
                }) },
                new Box { ReactiveChildren = new(() => {
                    Trace("counter-client");
                    return [new ClientWindow()];
                }) },
                new Label(counterLabel) { Style = new() { Signals = new() { Opacity = counterOpacity } } },
            ] };
            _ = counterLabel.Peek();
        }
        if (window.Title == "patch-label") label = "差分";
        var decoration = new WindowBorder { Children = [new Label { Text = label,
            Style = window.Id == "1" && pointerOpacity is not null ? new() { Signals = new() { Opacity = pointerOpacity } } : null },
            new ClientWindow(), new Button { OnClick = () => {
            Trace("handler");
            if (text == "after") processes?.Spawn(ProcessSpec.Shell("button"));
            if (AppDomain.CurrentDomain.GetData("ShojiWM.TestCleanup") is Action cleanup) {
                AppDomain.CurrentDomain.SetData("ShojiWM.TestCleanup", null);
                cleanup();
            }
            window.Close();
        } }] };
        if (window.Id != "2") return decoration;
        return new ManagedWindow {
            Rect = new() { X = -10.5, Y = 40, Width = 720, Height = 480 },
            Workspace = context.IsPreview ? "work" : 3,
            VisibleOutputs = context.IsPreview ? ["A", "B", "A"] : [],
            Idle = !window.IsFocused, Opacity = .75f,
            AllowTearing = false, ZIndex = -1, Tiled = true,
            OpaqueRegion = OpaqueRegionPolicy.Ignore,
            Transform = new() { Scale = 2, ScaleY = 1.5, TranslateX = 12 },
            Children = [decoration],
        };
    }

    public async ValueTask DisposeAsync()
    {
        Trace("dispose");
        cancellation.Cancel();
        if (timer is not null) await timer.DisposeAsync();
        if (task is not null) await task;
        thread?.Join();
        if (subscribed)
        {
            if (failure == "leak")
                AppDomain.CurrentDomain.SetData("ShojiWM.TestCleanup", (Action)(() => AppDomain.CurrentDomain.ProcessExit -= ProcessExit));
            else AppDomain.CurrentDomain.ProcessExit -= ProcessExit;
        }
        if (handle.IsAllocated) handle.Free();
        cancellation.Dispose();
        if (marker is not null) File.AppendAllText(marker, $"dispose:{text}\n");
    }
}
