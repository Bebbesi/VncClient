using System.Windows;
using System.Windows.Input;

namespace Vnc.App;

/// <summary>A window that draws its own title bar.</summary>
public class ChromeWindow : Window
{
    public ChromeWindow()
    {
        CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand,
            (_, _) => SystemCommands.MinimizeWindow(this)));
        CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            else SystemCommands.MaximizeWindow(this);
        }));
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand,
            (_, _) => SystemCommands.CloseWindow(this)));
        StateChanged += (_, _) => FitToScreen();
    }

    /// <summary>A maximised window with custom chrome overhangs the screen by its resize border.</summary>
    protected virtual void FitToScreen()
    {
        if (Content is FrameworkElement root)
            root.Margin = new Thickness(WindowState == WindowState.Maximized && WindowStyle != WindowStyle.None ? 7 : 0);
    }
}
