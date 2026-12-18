using Microsoft.UI.Xaml;

namespace Airhand.WinUI;

internal sealed partial class FullscreenControl
{
    internal async Task VerifyForPreviewAsync(string evidence, Action<bool, string> check,
        Func<FrameworkElement, string, Task> capture)
    {
        if (!AutomationLease.Active || !Environment.GetCommandLineArgs().Contains("--ui-offscreen"))
            throw new InvalidOperationException("Offscreen fixture only");
        try
        {
            ShowControl(true);
            host.UpdateLayout();
            await Task.Delay(120);
            check(ActualWidth == 44 && ActualHeight == 44 && timer.IsRunning, "floating control fits its 44 DIP hit area and schedules docking");
            await capture(host, Path.ChangeExtension(evidence, ".ball.png"));
            Enter();
            check(!timer.IsRunning && ball.Background == hover, "hover pauses docking and brightens the control");
            await capture(host, Path.ChangeExtension(evidence, ".hover.png"));
            Leave();
            check(timer.IsRunning && timer.Interval.TotalSeconds == 3.5, "leaving starts a full 3.5 second delay");
            timer.Stop();
            Slide(true);
            check(animating, "docking starts animation");
            await Task.Delay(450);
            check(!animating && tab.Opacity == 1 && tab.ActualWidth == 22 && tab.ActualHeight == 44 &&
                Math.Abs(translation.X - (host.ActualWidth - 22)) < 1, "docking leaves a 22 x 44 DIP directional handle visible");
            await capture(host, Path.ChangeExtension(evidence, ".docked.png"));
            Enter();
            check(animating, "handle hover starts reveal animation");
            await Task.Delay(380);
            check(!animating && ball.Opacity == 1 && Math.Abs(translation.X - (host.ActualWidth - 44)) < 1,
                "reveal finishes at the same edge under the pointer");
        }
        finally { ShowControl(false); }
    }
}
