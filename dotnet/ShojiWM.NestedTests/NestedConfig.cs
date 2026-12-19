using System.Text.Json;
using ShojiWM.Wire;

namespace ShojiWM.NestedTests;

// The marker is part of a real server-side decoration. The test reads it
// from the outer X server, independently of runtime logs or cached trees.
public sealed class NestedConfig : IWindowConfig
{
    private const string ProbeId = "shoji.decoration.probe";
    private readonly AnimationVariable slide = new("slide");
    private readonly WindowStateKey<string> markerColor = new("marker", "#1375cd");
    private readonly WindowStateKey<bool> defaultDecoration = new("default-decoration", false);
    private bool reloaded;
    private ISignal<bool> tint = null!;
    private ISignal<bool> popupGreen = null!;
    private ISignal<bool> highlight = null!;
    private ISignal<bool> showLabel = null!;
    private ISignal<float> red = null!;
    private ISignal<bool> moved = null!;
    private ISignal<bool> pinned = null!;
    private ISignal<double> scale = null!;
    private ISignal<float> opacity = null!;
    private IReadOnlySignal<bool> mainVisible = null!;
    private IDisposable? hold;
    private WaylandWindow? client;
    private IWindowStack stack = null!;

    public WindowEffects? EvaluateLayerEffects(WaylandLayerSnapshot layer) =>
        layer.Namespace == "shoji.layer.probe" ? Paint(tint.Value ? [1, 0, 0] : [1, 1, 0]) : null;

    // Like the TS runtime, popup evaluations sample signals without subscribing.
    public WindowEffects? EvaluatePopupEffects(WaylandPopupSnapshot popup) =>
        popup.ParentKind == PopupParentKindSnapshot.Layer
            ? Paint(popupGreen.Value ? [0, 1, 0] : tint.Value ? [1, 0, 1] : reloaded ? [0, 0, 1] : [0, 1, 1]) : null;

    private static WindowEffects Paint(List<float> rgb) => new() {
        Behind = new() { Effect = new() {
            Input = EffectInput.Backdrop(),
            Pipeline = [EffectStage.FromShader(new() {
                Path = "marker.frag",
                Uniforms = [new() { Name = "marker_rgb", Width = 3, Values = rgb }],
            })],
        } },
    };

    public void Configure(IConfigBuilder config)
    {
        config.ConfigureDecoration(DecorationPolicy);
        RegisterProcesses(config);
        RegisterPointerProbe(config);
        var activeWorkspace = config.Signals.Create("main");
        mainVisible = activeWorkspace.Map(id => id == "main");
        config.Workspace.Configure(() => [
            new WorkspaceGroup("desk", [], [
                new Workspace("main", "Main") { Active = activeWorkspace.Peek() == "main" },
                new Workspace("work", "Work") { Active = activeWorkspace.Peek() == "work" },
            ]),
        ]);
        config.Workspace.Activated += activation => {
            if (activation.GroupId is not (null or "desk") || activation.WorkspaceId is not ("main" or "work")) return;
            activeWorkspace.Value = activation.WorkspaceId;
            config.Workspace.Reconfigure();
        };
        tint = config.Signals.Create(false);
        popupGreen = config.Signals.Create(false);
        config.Key.Bind("tint-layer", "Super+F12", () => tint.Value = !tint.Peek());
        config.Key.Bind("tint-popup", "Super+b", () => popupGreen.Value = !popupGreen.Peek());
        config.Key.Bind("hold-popup-tint", "Super+n", () => {
            tint.Value = !tint.Peek();
            hold?.Dispose();
            hold = config.Runtime.SuppressSsdRebuild(new() { OnViolation = SsdRebuildPolicy.FallbackLast });
            popupGreen.Value = !popupGreen.Peek();
        });
        stack = config.CreateWindowStack();
        highlight = config.Signals.Create(false);
        red = config.Signals.Create(1f);
        config.Key.Bind("toggle-red", "Super+u", () => red.Value = 1f - red.Peek());
        moved = config.Signals.Create(false);
        pinned = config.Signals.Create(false);
        scale = config.Signals.Create(1d);
        opacity = config.Signals.Create(1f);
        config.Key.Bind("toggle-placement", "Super+F1", () => moved.Value = !moved.Peek());
        config.Key.Bind("pin-right", "Super+F2", () => pinned.Value = true);
        config.Key.Bind("toggle-scale", "Super+F3", () => scale.Value = scale.Peek() == 1 ? .5 : 1);
        config.Key.Bind("toggle-opacity", "Super+F4", () => opacity.Value = opacity.Peek() == 1 ? .5f : 1);
        showLabel = config.Signals.Create(true);
        config.Key.Bind("hide-label", "Super+F5", () => showLabel.Value = false);
        config.Key.Bind("hold-highlight", "Super+F6", () => {
            hold ??= config.Runtime.SuppressSsdRebuild(new() {
                WindowIds = [client!.Id], OnViolation = SsdRebuildPolicy.FallbackLast,
            });
            highlight.Value = true;
        });
        config.Key.Bind("release-highlight", "Super+F7", () => {
            hold?.Dispose();
            hold = null;
        });
        config.Key.Bind("raise", "Super+F9", () => stack.Raise(client!));
        config.Key.Bind("lower", "Super+F10", () => stack.Lower(client!));
        config.Key.Bind("toggle-default-decoration", "Super+d", () => {
            if (client is not { } window) return;
            var useDefault = window.State(defaultDecoration);
            useDefault.Value = !useDefault.Peek();
        });
        const string wheelUpBinding = "recolor-wheel-up";
        const string wheelUpShortcut = "Super+WheelScrollUp";
        config.Key.Bind("recolor", "Super+F8", () => Recolor("#de3174"));
        config.Key.Bind("recolor-press", "Super+j", () => Recolor("#da6921"), KeyPhase.Press);
        config.Key.Bind("recolor-release", "Super+j", () => Recolor("#613db7"), KeyPhase.Release);
        config.Key.Bind(wheelUpBinding, wheelUpShortcut, () => Recolor("#ad4263"));
        config.Key.Bind("recolor-wheel-down", "Super+WheelScrollDown", () => {
            Recolor("#3ca7cb");
            config.Key.Bind(wheelUpBinding, wheelUpShortcut, () => Recolor("#73ca46"));
        });
        config.Events.Open += window => {
            if (window.AppId == ProbeId) return;
            client ??= window;
            if (reloaded) window.State(markerColor).Value = "#27b653";
            stack.Add(window);
            window.Transform = new() { Signals = new() { TranslateX = window.Animation.Signal(slide) } };
        };
        config.Events.Close += window => {
            if (client?.Id == window.Id) client = null;
        };
        var distance = config.Signals.Create(144d);
        var entry = new WindowAnimation {
            Channel = "entry",
            OffsetSignal = distance.Map(x => new OffsetAnimation {
                From = new() { X = x, Y = 0 }, To = new() { X = 48, Y = 0 }, Duration = 2000,
            }),
        };
        config.Key.Bind("schedule-entry", "Super+i", () => {
            client!.ScheduleAnimation(entry);
            distance.Value = 48;
        });
        config.Key.Bind("cancel-entry", "Super+o", () => client!.CancelAnimation(entry.Channel));
        config.CreateIpcServer().Handle("slide", (_, _) => {
            if (client is null) throw new InvalidOperationException("No live client");
            if (client.Rect is not { X: 80, Y: 80, Width: 256, Height: 256 })
                throw new InvalidOperationException("Missing managed placement on retained client");
            client.Animation.Start(slide, new() { Duration = 750, From = 0, To = 64 });
            return JsonSerializer.SerializeToElement(true);
        });
    }

    private void Recolor(string color)
    {
        if (client is not null) client.State(markerColor).Value = color;
    }

    private void RegisterPointerProbe(IConfigBuilder config)
    {
        var registered = false;
        var syncCount = 0;
        var asyncCount = 0;

        bool IsClientMotion(PointerMoveEventSnapshot motion) =>
            motion.Modifiers.Ctrl && client is { } window && motion.Target.WindowId == window.Id
            && !string.IsNullOrEmpty(motion.OutputName);

        void OnMove(PointerMoveEventSnapshot motion)
        {
            if (motion.Delta.X < 0 && IsClientMotion(motion)) {
                syncCount++;
                Recolor("#f14682");
            }
        }

        async ValueTask RecolorAsync()
        {
            await Task.Yield();
            asyncCount++;
            Recolor("#7264dc");
        }

        ValueTask OnMoveAsync(PointerMoveEventSnapshot motion)
        {
            if (motion.Delta.X <= 0 || !IsClientMotion(motion)) return ValueTask.CompletedTask;
            return config.Runtime.WithSsdRebuildSuppressed(
                new() { OnViolation = SsdRebuildPolicy.FallbackLast }, RecolorAsync);
        }

        config.Key.Bind("register-pointer-probe", "Super+p", () => {
            if (registered) return;
            config.Events.PointerMove += OnMove;
            config.Events.PointerMoveAsync += OnMoveAsync;
            registered = true;
        });
        config.Key.Bind("unregister-pointer-probe", "Super+k", () => {
            if (registered) {
                config.Events.PointerMove -= OnMove;
                config.Events.PointerMoveAsync -= OnMoveAsync;
                registered = false;
            }
            Recolor("#ac3251");
        });
        config.Key.Bind("check-pointer-probe", "Super+l", () =>
            Recolor(syncCount == 1 && asyncCount == 1 ? "#297d95" : "#ee0000"));
    }

    private static void RegisterProcesses(IConfigBuilder config)
    {
        config.Env.Set("NESTED_SHARED", "shared");
        static ProcessSpec Probe(string name) => ProcessSpec.Exec("sh", "probe.sh", name) with {
            WorkingDirectory = "../probes",
            Environment = new Dictionary<string, string> { ["NESTED_LOCAL"] = "local" },
        };
        var processes = config.Process;
        processes.Once("session", Probe("session"));
        processes.Once("version", Probe("version"), RunPolicy.OncePerConfigVersion);
        processes.Service("failure", Probe("failure"), RestartPolicy.OnFailure);
        processes.Service("never", Probe("never"), RestartPolicy.Never);
        processes.Service("keep", Probe("keep"));
        processes.Service("restart", Probe("restart"), reload: ReloadPolicy.AlwaysRestart);
        processes.Service("replace", Probe("original"));
        config.Key.Bind("replace-process", "Super+F11", () => {
            processes.Service("replace", Probe("replacement"));
            processes.Once("live", Probe("live"));
            processes.Spawn(Probe("spawn"));
        });
    }

    public void OnEnable(string reason)
    {
        reloaded = reason == "reload";
    }

    private WindowDecorationModeSnapshot DecorationPolicy(WaylandWindow window,
        WindowDecorationPolicyContextSnapshot context)
    {
        if (window.AppId != ProbeId || !context.CanNegotiate || context.Protocol is not
            (WindowDecorationProtocolSnapshot.XdgDecorationV1 or WindowDecorationProtocolSnapshot.KdeServerDecoration))
            return WindowDecorationModeSnapshot.Server;
        return context.Reason switch {
            WindowDecorationPolicyReasonSnapshot.Initial => WindowDecorationModeSnapshot.Server,
            WindowDecorationPolicyReasonSnapshot.ClientRequest when context.ClientPreference is { } requested => requested,
            WindowDecorationPolicyReasonSnapshot.MetadataChanged when window.Title == "prefer-client" && !reloaded
                => WindowDecorationModeSnapshot.Client,
            WindowDecorationPolicyReasonSnapshot.ClientUnset when context.ClientPreference is null
                => WindowDecorationModeSnapshot.Server,
            WindowDecorationPolicyReasonSnapshot.Reload when reloaded => WindowDecorationModeSnapshot.Server,
            _ => window.Signals.Decoration.Value.Mode,
        };
    }

    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => window.AppId == ProbeId;

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        if (window.AppId == ProbeId) {
            var mode = window.Signals.Decoration.Map(state =>
                state.Mode == WindowDecorationModeSnapshot.Client ? "#27d598" : "#f783ab");
            return new ManagedWindow {
                Rect = new() { X = 460, Y = 80, Width = 160, Height = 180 },
                Children = [new WindowBorder { Children = [new Box {
                    Direction = LayoutDirection.Column,
                    Children = [
                        new Box { Style = new() { Height = 20, Signals = new() { Background = mode } } },
                        new ClientWindow(),
                    ],
                }] }],
            };
        }
        var color = window.State(markerColor);
        var primary = client?.Id == window.Id;
        var useDefaultDecoration = primary && window.State(defaultDecoration).Value;
        var bright = new ShaderUniformScalar(highlight.Map(on => on ? 1f : 0f));
        return new ManagedWindow {
            Transform = new() {
                Signals = primary ? new() {
                    Scale = scale,
                    OriginX = pinned.Map(on => on ? 1d : .5),
                    ScaleY = pinned.Map(on => on ? 1d : scale.Value),
                } : null,
            },
            Signals = new() {
                ZIndex = stack.ZIndex(window), Opacity = primary ? opacity : null,
                Visible = mainVisible,
                RectX = moved.Map(on => on ? 112d : 80),
                RectY = moved.Map(on => on ? 128d : 80),
                RectWidth = moved.Map(on => on ? 320d : 256),
                RectHeight = moved.Map(on => on ? 288d : 256),
                ForceRectSize = moved,
            },
            Children = useDefaultDecoration ? [DefaultWindowComposition.Render(window)] : [new WindowBorder {
                Children = [new Box {
                    Direction = LayoutDirection.Column,
                    Children = [
                        new Component(hooks => Marker(hooks, primary, color)),
                        new ShaderEffect {
                            Style = new() { Height = 6 },
                            Shader = new() {
                                Input = EffectInput.FromShader(new() {
                                    Path = "strip.frag",
                                    Uniforms = [
                                        ShaderUniform.Vector("strip_color", 1, bright),
                                        ShaderUniform.ComponentArray("strip_pairs", 2, bright, 0, 0, new ShaderUniformScalar(red)),
                                    ],
                                }),
                            },
                        },
                        new Box {
                            Style = new() { Height = 24, Background = "#000000" },
                            Children = [
                                new Image(highlight.Map(on => on ? "on.svg" : "off.svg")) {
                                    Style = new() { Width = 24, Height = 24 },
                                },
                                new Box {
                                    ReactiveChildren = new(() => showLabel.Value ? [
                                        new Label(highlight.Map(on => on ? "MMMM" : "M")) {
                                            Style = new() { FontSize = 18, Color = "#ffffff" },
                                        },
                                    ] : []),
                                },
                                new Button {
                                    Id = "move", Style = new() { Width = 120, Height = 24, Background = "#215482" },
                                    OnClick = () => moved.Value = !moved.Peek(),
                                },
                            ],
                        },
                        new ClientWindow(),
                    ],
                }],
            }],
        };
    }

    private CompositionNode Marker(IComponentContext hooks, bool primary, ISignal<string> color)
    {
        var active = hooks.UseState(false);
        var markerColor = hooks.UseState(color.Peek());
        hooks.UseEffect(() => {
            void Sync() => markerColor.Value = color.Peek();
            return color.Subscribe(Sync).Dispose;
        });
        // Keep the click result under the pressed style until release.
        var background = hooks.UseComputed(() => highlight.Value ? "#f26734" :
            active.Value ? "#9e36ea" : markerColor.Value);
        var marker = primary ? new Style { Height = 28, Signals = new() { Background = background } }
            : new Style { Height = 28, Background = "#4463bf" };
        return new Button {
            Id = "marker",
            Style = marker,
            OnHoverChange = hovered => { if (hovered) color.Value = "#36cbea"; },
            OnActiveChange = pressed => active.Value = pressed,
            OnClick = () => color.Value = "#e2af13",
        };
    }
}
