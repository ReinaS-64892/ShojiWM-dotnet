using ShojiWM.Wire;

namespace ShojiWM;

/// The default decoration used by ShojiWM.
public static class DefaultWindowComposition
{
    private const int TitlebarHeight = 30;

    public static CompositionNode Render(WaylandWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return new Component(hooks => {
            var focused = window.IsFocused;
            var decoration = window.Decoration;
            var closeHovered = hooks.UseState(false);
            var closeActive = hooks.UseState(false);
            var closeBackground = hooks.UseComputed(() =>
                closeActive.Value ? "#d63b3b" : closeHovered.Value ? "#b32626" : "#8a1c1c");

            if (decoration.Mode == WindowDecorationModeSnapshot.Client && decoration is not {
                ClientPreference: WindowDecorationModeSnapshot.Server,
                ConfiguredMode: WindowDecorationModeSnapshot.Server,
            }) return new ClientWindow();

            // The compositor resolves AppIcon, while the component tracks icon changes.
            _ = window.Icon;
            return new WindowBorder {
                Style = new() {
                    Border = new() { Px = 2, Color = focused ? "#d7ba7d" : "#4f5666" },
                    BorderRadius = 20,
                    Background = "#101319",
                },
                Children = [new Box {
                    Direction = LayoutDirection.Column,
                    Children = [
                        new Box {
                            Style = new() {
                                Height = TitlebarHeight, PaddingX = 20, Gap = 8, AlignItems = "center",
                                Background = focused ? "#1f2430" : "#2a2f3a",
                            },
                            Children = [
                                new AppIcon { Style = new() { Width = 16, Height = 16 } },
                                new Label {
                                    Text = window.Title,
                                    Style = new() {
                                        Color = focused ? "#f5f7fa" : "#c9d1d9", FontSize = 13, FontWeight = 600,
                                    },
                                },
                                new Box { Style = new() { FlexGrow = 1 } },
                                new Button {
                                    OnHoverChange = value => closeHovered.Value = value,
                                    OnActiveChange = value => closeActive.Value = value,
                                    WindowAction = WireWindowAction.Close,
                                    Style = new() {
                                        Width = 18, Height = 18, BorderRadius = 9,
                                        Signals = new() {
                                            Background = closeBackground,
                                            Border = window.Signals.IsFocused.Map(static isFocused => new WireBorderValue {
                                                Px = isFocused ? 1 : 0, Color = "#f5f7fa",
                                            }),
                                        },
                                    },
                                },
                            ],
                        },
                        new ClientWindow(),
                    ],
                }],
            };
        });
    }
}
