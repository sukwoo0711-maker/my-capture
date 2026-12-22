using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace MyCapture.Setup.Tests;

public sealed class SetupWindowTests
{
    [Theory]
    [InlineData(false, true, false, 0, true)]
    [InlineData(false, false, false, 0, false)]
    [InlineData(false, true, true, 0, false)]
    [InlineData(false, true, false, 14, false)]
    [InlineData(true, true, false, 0, false)]
    public void WindowGuardsWorkAndRequiresFinishToRequestLaunch(bool uninstall, bool checkLaunch, bool titleClose, int result, bool launchRequested)
    {
        Fixture.Sta(() =>
        {
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("ko-KR");
            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var timer = new System.Windows.Forms.Timer { Interval = 20 })
            {
                int uiThread = Thread.CurrentThread.ManagedThreadId, workThread = uiThread;
                bool guarded = false;
                Exception? error = null;
                var log = new SetupLog(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "setup-window-tests.log"), AppDomain.CurrentDomain.BaseDirectory, true, uninstall);
                Func<ISetupProgress, int> work = progress =>
                {
                    workThread = Thread.CurrentThread.ManagedThreadId;
                    using (new OperationMutex())
                    {
                        progress.Version("4.5.2"); progress.Stage(SetupStage.ExtractingFiles); progress.Files(2, 3);
                        started.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not release setup work.");
                        return result;
                    }
                };
                WinFormsWarmUp.Ensure();
                using (var window = (Form)Activator.CreateInstance(typeof(SetupWindow), BindingFlags.Instance | BindingFlags.NonPublic,
                    null, new object[] { uninstall, log, work, (Action)(() => { }) }, CultureInfo.InvariantCulture)!)
                {
                    // The process's first WinForms window can take tens of seconds to come up on a busy runner;
                    // that start-up is not under test. The behaviour budget runs from the moment the window is shown.
                    DateTime deadline = DateTime.UtcNow.AddSeconds(120);
                    window.Shown += (_, __) => deadline = DateTime.UtcNow.AddSeconds(10);
                    timer.Tick += (_, __) =>
                    {
                        try
                        {
                            Assert.True(DateTime.UtcNow < deadline, "Setup window did not complete.");
                            if (!started.IsSet) return;
                            var finish = Field<Button>(window, "finish");
                            if (!guarded)
                            {
                                Assert.NotEqual(uiThread, workThread);
                                Assert.False(finish.Enabled);
                                Assert.True(finish.Parent!.ClientRectangle.Contains(finish.Bounds), "Finish must stay inside the footer.");
                                window.Close(); Assert.False(window.IsDisposed);
                                guarded = true; release.Set(); return;
                            }
                            if (!finish.Enabled) return;
                            var choice = Field<CheckBox>(window, "launchChoice");
                            Assert.Equal(!uninstall && result == 0, choice.Visible);
                            Assert.Equal(result != 0, Field<LinkLabel>(window, "openLog").Visible);
                            Assert.True(choice.Checked);
                            Assert.Same(finish, window.AcceptButton);
                            var text = new SetupStrings(CultureInfo.GetCultureInfo("ko-KR"));
                            Assert.Equal(result == 0 ? text.SuccessHeading(uninstall) : text.FailureHeading(uninstall), Field<Label>(window, "heading").Text);
                            choice.Checked = checkLaunch;
                            timer.Stop();
                            if (titleClose) window.Close(); else finish.PerformClick();
                        }
                        catch (Exception exception)
                        {
                            error = exception; timer.Stop(); release.Set();
                            typeof(SetupWindow).GetField("completed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                            window.Close();
                        }
                    };
                    timer.Start(); Application.Run(window);
                    if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                    Assert.True(guarded);
                    Assert.Equal(launchRequested, Field<bool>(window, "launchRequested"));
                    Assert.Equal(result, Field<int>(window, "exitCode"));
                }
            }
            return 0;
        });
    }

    [Theory][InlineData(1F)][InlineData(1.5F)][InlineData(2F)]
    public void ResultControlsRemainWithinTheDialogWhenScaled(float scale)
    {
        Fixture.Sta(() =>
        {
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("ko-KR");
            var log = new SetupLog(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "setup-window-layout.log"), AppDomain.CurrentDomain.BaseDirectory, true, false);
            using (var window = (Form)Activator.CreateInstance(typeof(SetupWindow), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { false, log, (Func<ISetupProgress, int>)(_ => 0), (Action)(() => { }) }, CultureInfo.InvariantCulture)!)
            {
                window.CreateControl(); window.Scale(new SizeF(scale, scale)); window.PerformLayout();
                foreach (int result in new[] { 0, 15 })
                {
                    typeof(SetupWindow).GetMethod("Complete", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, new object[] { result });
                    foreach (string field in new[] { "heading", "status", "progress", "launchChoice", "openLog", "finish" })
                    {
                        var control = Field<Control>(window, field);
                        Assert.True(control.Parent!.ClientRectangle.Contains(control.Bounds), field + " must remain within its parent.");
                    }
                    var status = Field<Label>(window, "status");
                    Size required = TextRenderer.MeasureText(status.Text, status.Font, new Size(status.Width, int.MaxValue), TextFormatFlags.WordBreak);
                    Assert.True(required.Height <= status.Height, "The result sentence must fit without clipping.");
                }
            }
            return 0;
        });
    }

    [Theory]
    [InlineData("ko-KR", 1F, "취소", "강제 종료")][InlineData("ko-KR", 1.5F, "취소", "강제 종료")][InlineData("ko-KR", 2F, "취소", "강제 종료")]
    [InlineData("en-US", 1F, "Cancel", "Force close")][InlineData("en-US", 2F, "Cancel", "Force close")]
    public void AnAppThatStaysOpenIsLeftToThePersonInTheSetupWindow(string culture, float scale, string cancel, string force)
    {
        Fixture.Sta(() =>
        {
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var log = new SetupLog(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "setup-window-close.log"), AppDomain.CurrentDomain.BaseDirectory, true, false);
            foreach (string pressed in new[] { "finish", "forceClose", "" })
            using (var window = (SetupWindow)Activator.CreateInstance(typeof(SetupWindow), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { false, log, (Func<ISetupProgress, int>)(_ => 0), (Action)(() => { }) }, CultureInfo.InvariantCulture)!)
            {
                Assert.NotEqual(IntPtr.Zero, window.Handle); window.Scale(new SizeF(scale, scale)); window.PerformLayout();
                var finish = Field<Button>(window, "finish"); var forceClose = Field<Button>(window, "forceClose"); var status = Field<Label>(window, "status");
                window.Stage(SetupStage.StoppingApplication);
                Assert.Equal(AppCloseChoice.Wait, window.AppStillRunning(TimeSpan.FromSeconds(9))); Application.DoEvents();
                Assert.False(finish.Enabled || Shown(forceClose));

                Assert.Equal(AppCloseChoice.Wait, window.AppStillRunning(TimeSpan.FromSeconds(10))); Application.DoEvents();
                Assert.True(finish.Enabled && Shown(forceClose)); Assert.Equal(cancel, finish.Text); Assert.Equal(force, forceClose.Text);
                foreach (var button in new[] { finish, forceClose })
                {
                    Assert.True(button.Parent!.ClientRectangle.Contains(button.Bounds));
                    Assert.True(TextRenderer.MeasureText(button.Text, button.Font).Width < button.Width);
                }
                Assert.False(finish.Bounds.IntersectsWith(forceClose.Bounds));
                Size required = TextRenderer.MeasureText(status.Text, status.Font, new Size(status.Width, int.MaxValue), TextFormatFlags.WordBreak);
                Assert.True(required.Height <= status.Height, "The sentence must fit without clipping.");

                // Enter leaves the app alone. The app may also close by itself while the buttons are there.
                Assert.Same(finish, window.AcceptButton);
                if (pressed.Length == 0) { window.Stage(SetupStage.ReplacingVersion); Application.DoEvents(); }
                else typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Field<Button>(window, pressed), new object[] { EventArgs.Empty });
                Assert.False(finish.Enabled || Shown(forceClose));
                Assert.Equal(pressed == "finish" ? AppCloseChoice.Cancel : pressed.Length == 0 ? AppCloseChoice.Wait : AppCloseChoice.ForceClose,
                    window.AppStillRunning(TimeSpan.FromSeconds(9)));
            }
            return 0;
        });
    }

    /// <summary>The form itself is never shown here, so only the control's own flag says whether it would be.</summary>
    private static bool Shown(Control control) =>
        (bool)typeof(Control).GetMethod("GetState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, new object[] { 2 })!;

    private static T Field<T>(Form window, string name) =>
        (T)typeof(SetupWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
}

/// <summary>
/// Shows one throwaway dialog with the setup window's kinds of controls per test process, so
/// the first-window cost (GDI+, fonts, common controls, shell icon lookup) stays out of timed checks.
/// </summary>
internal static class WinFormsWarmUp
{
    private static int done;
    internal static void Ensure()
    {
        if (Volatile.Read(ref done) != 0) return;
        using (var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000),
            Font = new Font("Segoe UI", 9F), Icon = Icon.ExtractAssociatedIcon(Program.Executable) })
        {
            form.Controls.AddRange(new Control[] { new Label { Text = "MyCapture", Font = new Font("Segoe UI", 9F, FontStyle.Bold) },
                new ProgressBar { Value = 50 }, new CheckBox { Text = "MyCapture" }, new LinkLabel { Text = "MyCapture" }, new Button { Text = "MyCapture" } });
            form.Show(); form.Refresh(); Application.DoEvents(); form.Close();
        }
        Volatile.Write(ref done, 1);
    }
}
