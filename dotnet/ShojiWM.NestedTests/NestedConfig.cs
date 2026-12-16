using System.Text.Json;

namespace ShojiWM.NestedTests;

// The marker is part of a real server-side decoration. The test reads it
// from the outer X server, independently of runtime logs or cached trees.
public sealed class NestedConfig : IWindowConfig
{
    private readonly AnimationVariable slide = new("slide");
    private ISignal<string> color = null!;
    private ISignal<bool> active = null!;
    private IReadOnlySignal<string> background = null!;
    private WaylandWindow? client;

    public void Configure(IConfigBuilder config)
    {
        color = config.Signals.Create("#1375cd");
        active = config.Signals.Create(false);
        // Click is dispatched on press. Keep its result under the pressed
        // style until release so both callbacks produce observable frames.
        background = config.Signals.Computed(() => active.Value ? "#9e36ea" : color.Value);
        config.Key.Bind("recolor", "Super+F8", () => color.Value = "#de3174");
        config.Events.Open += window => {
            window.Transform = new() { Signals = new() { TranslateX = window.Animation.Signal(slide) } };
        };
        config.CreateIpcServer().Handle("slide", (_, _) => {
            if (client is null) throw new InvalidOperationException("No live client");
            client.Animation.Start(slide, new() { Duration = 750, From = 0, To = 64 });
            return JsonSerializer.SerializeToElement(true);
        });
    }

    public void OnEnable(string reason)
    {
        if (reason == "reload") color.Value = "#27b653";
    }

    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        if (!context.IsPreview) client = window;
        return new WindowBorder {
            Children = [new Box {
                Direction = LayoutDirection.Column,
                Children = [
                    new Button {
                        Id = "marker",
                        Style = new() { Height = 28, Signals = new() { Background = background } },
                        OnHoverChange = hovered => { if (hovered) color.Value = "#36cbea"; },
                        OnActiveChange = pressed => active.Value = pressed,
                        OnClick = () => color.Value = "#e2af13",
                    },
                    new ClientWindow(),
                ],
            }],
        };
    }
}
