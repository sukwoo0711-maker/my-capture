using System.Windows;
using MyCapture.App.Settings;
using MyCapture.Core.Settings;

namespace MyCapture.App.Gallery;

/// <summary>
/// Once per installation, after the item limit first moves captures to the Recycle Bin, the
/// status line says how many and offers the setting that decides it.
/// </summary>
internal sealed partial class GalleryWindow
{
    /// <summary>Opens the settings window at the item limit. Tests replace it.</summary>
    internal Action OpenItemLimitSetting { get; set; } = static () =>
    {
        ShortcutHelpWindow.OpenSettings?.Invoke();
        Application.Current?.Windows.OfType<SettingsWindow>().FirstOrDefault()?.ShowSetting(nameof(SettingsDraft.MaxItems));
    };

    /// <summary>The library is on screen here; the retention notice goes first when both wait.</summary>
    private void ShowPendingCapacityNotice(RecoverableLibraryService recovery)
    {
        if (recovery.TakeCapacityNotice() is not int count) return;
        ShowActionStatus(UiText.Format("Capacity_Notice", count), UiText.Get("Capacity_NoticeAction"),
            UiText.Get("Capacity_NoticeActionName"), () =>
            {
                OpenItemLimitSetting();
                return Task.CompletedTask;
            });
    }
}
