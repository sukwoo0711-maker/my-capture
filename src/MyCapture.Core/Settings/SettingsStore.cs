using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Diagnostics;
using MyCapture.Core.Recording;
using MyCapture.Core.Serialization;
using MyCapture.Core.Storage;

namespace MyCapture.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/>.
/// </summary>
/// <remarks>
/// <para>
/// Writes are debounced by the caller. Background requests coalesce while a write
/// is in progress, and all saves share one writer. Every write is atomic and a
/// corrupt file never prevents the app from starting.
/// </para>
/// <para>
/// Values are clamped on load rather than trusted. Settings files are hand-edited
/// and roam between machines, and a <c>MaxItems</c> of 0 or a negative debounce
/// would break the app in ways that are hard to attribute back to a config typo.
/// </para>
/// </remarks>
public sealed class SettingsStore
{
    /// <summary>
    /// Indented and camelCase: this file is documented as user-editable.
    /// </summary>
    private static readonly JsonSerializerOptions SerializerOptions = JsonDefaults.Readable;

    private readonly AppPaths _paths;
    private readonly ILogger<SettingsStore> _log;
    private readonly object _writeGate = new();
    private readonly object _pendingGate = new();
    private (AppSettings Snapshot, string FailureMessage, long Version)? _pendingSave;
    private Task _backgroundSave = Task.CompletedTask;
    private long _nextSaveVersion;
    private long _lastSavedVersion;

    public SettingsStore(AppPaths paths, ILogger<SettingsStore> log)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Non-fatal problems found during the last <see cref="Load"/>, suitable for
    /// showing in the settings window.
    /// </summary>
    public IReadOnlyList<string> LastLoadWarnings { get; private set; } = [];

    /// <summary>True only on the launch that repairs and persists unsafe legacy hotkeys.</summary>
    public bool LastLoadMigratedUnsafeHotkeys { get; private set; }

    /// <summary>True when the last <see cref="Load"/> assigned the reopen shortcut, which the user never chose.</summary>
    public bool LastLoadAssignedRestoreClosedPin { get; private set; }

    /// <summary>
    /// The scale of the main display, asked once to take over annotation sizes from an earlier version
    /// (see <see cref="AnnotationSizes"/>).
    /// </summary>
    public Func<double>? MainDisplayScale { get; set; }

    /// <summary>Clock for the Store rating first-seen stamp; replaced by tests.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Durable writer; replaced by tests to control slow or failed storage.</summary>
    internal Action<string, string> WriteAllText { get; init; } = AtomicFile.WriteAllText;

    public AppSettings Load()
    {
        string settingsFile;
        var warnings = new List<string>();
        string? text;
        try
        {
            settingsFile = ValidatedFilePaths.SettingsFileWithinRoot(_paths.DataRoot, _paths.SettingsFile);
            _paths.EnsureCreated();
            AtomicFile.CleanUpTemp(settingsFile);
            text = AtomicFile.ReadAllTextWithRecovery(settingsFile, candidate => TryDeserialize(candidate, out _));
        }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            warnings.Add(UiText.Get("Text_2CD093B673E5"));
            _log.LogWarning("Settings path could not be read; using defaults");
            // Do not trigger welcome-card persistence or compatibility writes to an invalid path.
            var defaults = new AppSettings { General = { IsFirstRun = false } };
            KeepEveryCapture(defaults.Queue);
            Sanitize(defaults, warnings);
            LastLoadMigratedUnsafeHotkeys = false;
            LastLoadAssignedRestoreClosedPin = defaults.Hotkeys.RestoreClosedPin.IsAssigned;
            LastLoadWarnings = warnings;
            return defaults;
        }

        AppSettings settings;

        if (text is null)
        {
            bool existed = File.Exists(settingsFile);
            if (existed)
            {
                warnings.Add(UiText.Get("Text_2CD093B673E5"));
                _log.LogWarning("Settings file exists but could not be parsed; using defaults");
            }

            // A missing file is a new installation and starts from the new-install defaults.
            // An unreadable existing file belongs to an existing user, whose legacy defaults
            // (and so whose global shortcuts) stay as before, except the library limits.
            settings = existed ? new AppSettings() : NewInstallDefaults.Create();
            if (existed) KeepEveryCapture(settings.Queue);
            settings.General.IsFirstRun = !existed;
        }
        else if (TryDeserialize(text, out AppSettings? parsed) && parsed is not null)
        {
            settings = parsed;
        }
        else
        {
            // ReadAllTextWithRecovery already validated the text, so reaching here
            // means the validator and the real parse disagree. Treat as corrupt.
            warnings.Add(UiText.Get("Text_1E94B43DC922"));
            _log.LogWarning("Settings text passed validation but failed to deserialize; using defaults");
            settings = new AppSettings();
            KeepEveryCapture(settings.Queue);
        }

        bool reopenKeyUnassigned = !settings.Hotkeys.RestoreClosedPin.IsAssigned;
        LastLoadMigratedUnsafeHotkeys = Sanitize(settings, warnings);
        LastLoadAssignedRestoreClosedPin = reopenKeyUnassigned && settings.Hotkeys.RestoreClosedPin.IsAssigned;
        LastLoadWarnings = warnings;

        // The Store rating first-seen time is stamped at the first load that knows about it (the
        // invitation no longer waits on it). The stamp stays in memory and reaches disk with the
        // next ordinary save (a counted capture, applied settings or the welcome card). Loading
        // never writes just to record it, so a linked or corrupt settings file is left exactly as it was.
        StoreRatingPolicy.EnsureFirstSeen(settings.StoreRating, Clock.GetUtcNow());

        // A token written by 2.4.0 sits in plaintext on disk. Re-save it once so the
        // DPAPI converter rewrites it encrypted; a marker in the text means it already is.
        if (LastLoadMigratedUnsafeHotkeys || (settings.GitHub.Token.Length > 0
            && text is not null
            && !text.Contains(DpapiSecretConverter.EncryptedPrefix, StringComparison.Ordinal)))
        {
            _log.LogInformation("Persisting settings compatibility repairs");
            Save(settings);
        }

        return settings;
    }

    /// <summary>
    /// The library limits while the user's own cannot be read: nothing expires, and the library keeps as many items as
    /// the setting allows. Any lower number could move captures the user was keeping to the Recycle Bin.
    /// </summary>
    private static void KeepEveryCapture(QueueSettings queue)
    {
        NewInstallDefaults.ApplyLibraryRetention(queue);
        queue.MaxItems = SettingsRanges.MaxItems.Max;
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        long version;
        lock (_pendingGate)
        {
            version = ++_nextSaveVersion;
            _pendingSave = null;
        }
        lock (_writeGate)
        {
            // A newer request may have finished while this caller waited for the writer.
            if (version < _lastSavedVersion) return;
            SaveCore(settings);
            _lastSavedVersion = version;
        }
    }

    /// <summary>
    /// Queues an independent snapshot taken with <see cref="AppSettingsClone.DeepClone"/>
    /// on the caller's thread. Ownership transfers to the writer: do not mutate it again.
    /// Only the latest waiting snapshot is kept. Failures are logged as warnings.
    /// </summary>
    public void SaveInBackground(AppSettings snapshot, string failureMessage = "Could not save settings")
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_pendingGate)
        {
            _pendingSave = (snapshot, failureMessage, ++_nextSaveVersion);
            if (_backgroundSave.IsCompleted)
                _backgroundSave = Task.Run(WritePendingSaves);
        }
    }

    /// <summary>
    /// Waits for background saves already queued by the caller. Returns false on timeout;
    /// the writer continues. Stop producing saves before using this during shutdown.
    /// </summary>
    public bool WaitForPendingSaves(TimeSpan timeout)
    {
        Task pending;
        lock (_pendingGate) pending = _backgroundSave;
        return pending.Wait(timeout);
    }

    private void WritePendingSaves()
    {
        while (true)
        {
            lock (_writeGate)
            {
                (AppSettings Snapshot, string FailureMessage, long Version) save;
                lock (_pendingGate)
                {
                    if (_pendingSave is not { } pending)
                    {
                        _backgroundSave = Task.CompletedTask;
                        return;
                    }
                    save = pending;
                    _pendingSave = null;
                }
                if (save.Version < _lastSavedVersion) continue;
                try
                {
                    SaveCore(save.Snapshot);
                    _lastSavedVersion = save.Version;
                }
                catch (Exception error) { _log.LogWarning(error, "{Message}", save.FailureMessage); }
            }
        }
    }

    private void SaveCore(AppSettings settings)
    {
        // Canonicalize an old in-memory value without mutating the caller's settings.
        AppSettings snapshot = settings.Ocr.Quality == OcrQuality.Enhanced ? settings.DeepClone() : settings;
        string json = JsonSerializer.Serialize(snapshot, SerializerOptions);
        WriteAllText(_paths.SettingsFile, json);

        _log.LogDebug("Settings saved to {Path}", LogText.SingleLine(_paths.SettingsFile));
    }

    /// <summary>Creates the settings file only after the welcome card is dismissed.</summary>
    public void CompleteFirstRun(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Save(settings);
        settings.General.IsFirstRun = false;
    }

    /// <summary>
    /// Writes the settings as a portable JSON file the user picks. Secrets are never
    /// exported: the GitHub PAT is DPAPI-encrypted per machine and per user, so a copied
    /// blob could not be decrypted elsewhere anyway — the field is simply omitted instead.
    /// The exported payload keeps the live settings file's shape, so ImportFrom uses one
    /// code path.
    /// </summary>
    public void ExportTo(AppSettings settings, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        // Clone through JSON (the converter decrypts the token in memory) and blank the
        // secret before writing the portable copy. The live settings are not mutated.
        AppSettings exportable = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(settings, SerializerOptions),
            SerializerOptions)!;
        exportable.GitHub.Token = string.Empty;
        if (exportable.Ocr.Quality == OcrQuality.Enhanced)
            OcrQualityProfile.Synchronize(exportable.Ocr);

        string json = JsonSerializer.Serialize(exportable, SerializerOptions);
        AtomicFile.WriteAllText(destinationPath, json);
        _log.LogInformation("Settings exported to {Path}", LogText.SingleLine(destinationPath));
    }

    /// <summary>
    /// Reads a settings file produced by <see cref="ExportTo"/> (or a live settings file)
    /// and returns a clamped copy. Throws on unreadable JSON so the caller can surface a
    /// clear message; the running settings are untouched either way.
    /// </summary>
    public AppSettings ImportFrom(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        // The chooser authorizes an existing JSON file, including linked or cloud-backed
        // files. Keep that policy distinct from strict app-owned temporary directories.
        string selectedFile = ValidatedFilePaths.SelectedFile(sourcePath, ".json");
        string text = File.ReadAllText(selectedFile);
        if (!TryDeserialize(text, out AppSettings? parsed) || parsed is null)
        {
            throw new InvalidDataException(UiText.Get("Settings_ImportFailed"));
        }

        var warnings = new List<string>();
        Sanitize(parsed, warnings);
        _log.LogInformation("Settings imported from {Path}", LogText.SingleLine(selectedFile));
        return parsed;
    }

    private static bool TryDeserialize(string text, out AppSettings? settings)
    {
        settings = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(text, SerializerOptions);
            return settings is not null;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Forces every value into a range the app can actually operate in.
    /// </summary>
    private bool Sanitize(AppSettings s, List<string> warnings)
    {
        if (s.SchemaVersion < 3)
        {
            var previousRecordingHotkey = new Hotkey(HotkeyModifiers.Control, Hotkey.VkX);
            if (s.Hotkeys.RecordRegion == previousRecordingHotkey)
            {
                s.Hotkeys.RecordRegion = new Hotkey(
                    HotkeyModifiers.Control | HotkeyModifiers.Shift,
                    Hotkey.VkX);
                warnings.Add(UiText.Get("Text_E145645E75F3"));
            }

            s.SchemaVersion = 3;
        }

        if (s.SchemaVersion < 4)
        {
            // 2.2.0 moved the GitHub URL default from F4 to F9. Only the bare F4 default
            // is migrated; a user-chosen binding that includes F4 keeps working.
            if (s.Hotkeys.UploadGitHubImage == new Hotkey(HotkeyModifiers.None, Hotkey.VkF4))
            {
                s.Hotkeys.UploadGitHubImage = new Hotkey(HotkeyModifiers.None, Hotkey.VkF9);
                warnings.Add(UiText.Get("Text_3AE1B1D2C640"));
            }

            s.SchemaVersion = 4;
        }

        // --- Queue ---
        try { s.Queue.FolderFilePrefix = MyCapture.Core.Queue.CaptureFolderNaming.NormalizePrefix(s.Queue.FolderFilePrefix); }
        catch (ArgumentException) { s.Queue.FolderFilePrefix = MyCapture.Core.Queue.CaptureFolderNaming.DefaultPrefix; }
        if (s.Queue.DefaultCaptureFolderId == Guid.Empty) s.Queue.DefaultCaptureFolderId = null;

        // The floor of 10 is not arbitrary: below that, capturing a handful of
        // screenshots in a row would start evicting work the user is still using.
        s.Queue.MaxItems = ClampWithWarning(
            s.Queue.MaxItems, 10, 5000, nameof(QueueSettings.MaxItems), warnings);

        // Unused by this version and absent from the settings window, so no warning names it. The clamp only
        // keeps the value that is written back inside the range earlier versions accept after a rollback.
        s.Queue.MaxBytes = Math.Clamp(s.Queue.MaxBytes, SettingsRanges.MaxBytes.Min, SettingsRanges.MaxBytes.Max);

        s.Queue.ThumbnailLongEdge = ClampWithWarning(
            s.Queue.ThumbnailLongEdge, 96, 1024, nameof(QueueSettings.ThumbnailLongEdge), warnings);

        // "Never" is stored above the hour range on purpose (see CaptureRetention.NeverHours).
        if (!MyCapture.Core.Queue.CaptureRetention.IsNever(s.Queue.ImageRetentionHours))
        {
            s.Queue.ImageRetentionHours = ClampWithWarning(
                s.Queue.ImageRetentionHours,
                SettingsRanges.ImageRetentionHours.Min,
                SettingsRanges.ImageRetentionHours.Max,
                nameof(QueueSettings.ImageRetentionHours),
                warnings);
        }

        // --- Export ---
        if (string.IsNullOrWhiteSpace(s.Export.FileNamePattern))
        {
            s.Export.FileNamePattern = MyCapture.Core.Storage.QuickSaveNaming.DefaultPattern;
            warnings.Add(UiText.Get("Text_55D025693B34"));
        }

        // --- Capture ---
        s.Capture.DelaySeconds = ClampWithWarning(
            s.Capture.DelaySeconds, 0, 60, nameof(CaptureSettings.DelaySeconds), warnings);

        s.Capture.RegionHistoryLimit = ClampWithWarning(
            s.Capture.RegionHistoryLimit, 1, 200, nameof(CaptureSettings.RegionHistoryLimit), warnings);

        // A bookkeeping counter, not a preference: repaired silently.
        s.Capture.StartGuideShownCount = CaptureStartGuidePolicy.Normalize(s.Capture.StartGuideShownCount);
        s.Capture.KeyPanelShownCount = CaptureKeyPanelPolicy.Normalize(s.Capture.KeyPanelShownCount);

        // --- Recording ---
        s.Recording.Watermark = (s.Recording.Watermark ?? new()).Normalize();
        int recordingFps = (int)s.Recording.FrameRate;
        if (!SettingsRanges.RecordingFrameRates.Contains(recordingFps))
        {
            warnings.Add(UiText.Format("Text_6C10CBA5050D", recordingFps));
            s.Recording.FrameRate = RecordingFrameRate.Fps30;
        }

        s.Recording.StartDelaySeconds = ClampWithWarning(
            s.Recording.StartDelaySeconds,
            SettingsRanges.RecordingStartDelaySeconds.Min,
            SettingsRanges.RecordingStartDelaySeconds.Max,
            nameof(RecordingSettings.StartDelaySeconds),
            warnings);

        // The JSON converter already reads unknown names and numbers as Auto; this catches a
        // value assigned in code so an undefined mode never reaches the recorder.
        if (!Enum.IsDefined(s.Recording.CaptureMode))
        {
            s.Recording.CaptureMode = RecordingCaptureMode.Auto;
        }

        // --- Pin ---
        // The upper bound keeps a mistyped value from making Ctrl+click feel broken.
        s.Pin.CtrlClickDebounceMs = ClampWithWarning(
            s.Pin.CtrlClickDebounceMs, 120, 800, nameof(PinSettings.CtrlClickDebounceMs), warnings);

        // 0.2 floor: a fully transparent pinned window is unrecoverable by mouse.
        s.Pin.InitialOpacity = ClampWithWarning(
            s.Pin.InitialOpacity, 0.2, 1.0, nameof(PinSettings.InitialOpacity), warnings);

        s.Pin.ClosedWindowRestoreLimit = ClampWithWarning(
            s.Pin.ClosedWindowRestoreLimit, 0, 100, nameof(PinSettings.ClosedWindowRestoreLimit), warnings);

        if (s.Pin.RestoreOpenPinsRevision < 1)
        {
            // Open-pin restore became the default for existing users too. It was off for files
            // written before that, so turn it on once; Settings writes the marker with any later choice.
            s.Pin.RestoreOpenPinsOnLaunch = true;
            s.Pin.RestoreOpenPinsRevision = 1;
        }

        s.Pin.ZoomStep = ClampWithWarning(
            s.Pin.ZoomStep, 0.02, 0.5, nameof(PinSettings.ZoomStep), warnings);

        // --- Annotation ---
        s.Annotation.StrokeThickness = ClampWithWarning(
            s.Annotation.StrokeThickness, SettingsRanges.StoredStrokeThickness.Min, SettingsRanges.StoredStrokeThickness.Max,
            nameof(AnnotationDefaults.StrokeThickness), warnings);

        s.Annotation.FontSize = ClampWithWarning(
            s.Annotation.FontSize, SettingsRanges.StoredFontSize.Min, SettingsRanges.StoredFontSize.Max,
            nameof(AnnotationDefaults.FontSize), warnings);

        AnnotationSizes.Adopt(s.Annotation, MainDisplayScale);

        // The old default was stored as 90 but always painted as 110. A newly
        // entered 35% converts to 89, so it remains distinct from that old default.
        if (s.Annotation.HighlighterAlpha == 90) s.Annotation.HighlighterAlpha = 110;
        s.Annotation.MosaicBlockSize = ClampWithWarning(
            s.Annotation.MosaicBlockSize, 2, 128, nameof(AnnotationDefaults.MosaicBlockSize), warnings);

        s.Annotation.BlurRadius = ClampWithWarning(
            s.Annotation.BlurRadius, SettingsRanges.BlurRadius.Min, SettingsRanges.BlurRadius.Max,
            nameof(AnnotationDefaults.BlurRadius), warnings);

        // Editor bookkeeping (stamp placement), repaired without a warning.
        s.Annotation.Stamp.Normalize();

        if (string.IsNullOrWhiteSpace(s.Annotation.FontFamily))
        {
            s.Annotation.FontFamily = AnnotationDefaults.DefaultFontFamily;
        }

        s.Annotation.RecentFontFamilies = s.Annotation.RecentFontFamilies
            .Where(family => !string.IsNullOrWhiteSpace(family))
            .Select(family => family.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        // Trim the recent-colour list so a long-lived settings file cannot grow
        // without bound.
        const int recentColorLimit = 12;
        if (s.Annotation.RecentColors.Count > recentColorLimit)
        {
            s.Annotation.RecentColors = s.Annotation.RecentColors.Take(recentColorLimit).ToList();
        }

        // --- OCR ---
        s.Ocr.UpscaleFactor = ClampWithWarning(
            s.Ocr.UpscaleFactor, 1.0, 4.0, nameof(OcrSettings.UpscaleFactor), warnings);
        s.Ocr.Quality = OcrQualityProfile.ResolveLoaded(s.Ocr.Quality, s.Ocr.UpscaleFactor);
        OcrQualityProfile.Synchronize(s.Ocr);

        if (s.Ocr.PreferredLanguages.Count == 0)
        {
            s.Ocr.PreferredLanguages = ["ko-KR", "en-US"];
        }

        // Sanitize before OS registration, and persist once on load so an unsafe
        // 4.0.0 binding cannot return after restart. Missing properties retain defaults;
        // explicit unassigned optional commands remain unassigned.
        if (!HotkeySettings.TryParseExcludedPrograms(s.Hotkeys.ExcludedPrograms, out _))
        {
            s.Hotkeys.ExcludedPrograms = string.Empty;
            warnings.Add(UiText.Get("Hotkey.ExclusionsInvalid"));
        }
        bool migratedUnsafeHotkeys = false;
        bool reopenKeyUnassigned = !s.Hotkeys.RestoreClosedPin.IsAssigned;
        Hotkey Safe(Hotkey value)
        {
            if (value.IsSafeGlobalShortcut) return value;
            migratedUnsafeHotkeys = true;
            return Hotkey.None;
        }
        s.Hotkeys.Capture = Safe(s.Hotkeys.Capture);
        s.Hotkeys.OpenLibrary = Safe(s.Hotkeys.OpenLibrary);
        s.Hotkeys.PasteToScreen = Safe(s.Hotkeys.PasteToScreen);
        s.Hotkeys.HideAllPins = Safe(s.Hotkeys.HideAllPins);
        s.Hotkeys.ToggleClickThrough = Safe(s.Hotkeys.ToggleClickThrough);
        s.Hotkeys.RepeatLastRegion = Safe(s.Hotkeys.RepeatLastRegion);
        s.Hotkeys.CaptureWindow = Safe(s.Hotkeys.CaptureWindow);
        s.Hotkeys.CaptureFullScreen = Safe(s.Hotkeys.CaptureFullScreen);
        s.Hotkeys.RecordRegion = Safe(s.Hotkeys.RecordRegion);
        s.Hotkeys.UploadGitHubImage = Safe(s.Hotkeys.UploadGitHubImage);
        s.Hotkeys.ScrollingCapture = Safe(s.Hotkeys.ScrollingCapture);
        s.Hotkeys.DelayedCapture = Safe(s.Hotkeys.DelayedCapture);
        s.Hotkeys.RestoreClosedPin = Safe(s.Hotkeys.RestoreClosedPin);
        s.Hotkeys.CaptureText = Safe(s.Hotkeys.CaptureText);
        s.Hotkeys.PauseRecording = Safe(s.Hotkeys.PauseRecording);
        // --- Hotkeys ---
        // A capture hotkey that cannot be pressed makes the app inert, so an
        // unassigned value is restored rather than respected.
        if (!s.Hotkeys.Capture.IsAssigned)
        {
            s.Hotkeys.Capture = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Shift, Hotkey.VkC);
            warnings.Add(UiText.Get("Text_CFACAAC223E9"));
            Hotkey WithoutCaptureConflict(Hotkey value)
            {
                if (value != s.Hotkeys.Capture) return value;
                migratedUnsafeHotkeys = true;
                return Hotkey.None;
            }
            s.Hotkeys.OpenLibrary = WithoutCaptureConflict(s.Hotkeys.OpenLibrary);
            s.Hotkeys.PasteToScreen = WithoutCaptureConflict(s.Hotkeys.PasteToScreen);
            s.Hotkeys.HideAllPins = WithoutCaptureConflict(s.Hotkeys.HideAllPins);
            s.Hotkeys.ToggleClickThrough = WithoutCaptureConflict(s.Hotkeys.ToggleClickThrough);
            s.Hotkeys.RepeatLastRegion = WithoutCaptureConflict(s.Hotkeys.RepeatLastRegion);
            s.Hotkeys.CaptureWindow = WithoutCaptureConflict(s.Hotkeys.CaptureWindow);
            s.Hotkeys.CaptureFullScreen = WithoutCaptureConflict(s.Hotkeys.CaptureFullScreen);
            s.Hotkeys.RecordRegion = WithoutCaptureConflict(s.Hotkeys.RecordRegion);
            s.Hotkeys.UploadGitHubImage = WithoutCaptureConflict(s.Hotkeys.UploadGitHubImage);
            s.Hotkeys.ScrollingCapture = WithoutCaptureConflict(s.Hotkeys.ScrollingCapture);
            s.Hotkeys.DelayedCapture = WithoutCaptureConflict(s.Hotkeys.DelayedCapture);
            s.Hotkeys.RestoreClosedPin = WithoutCaptureConflict(s.Hotkeys.RestoreClosedPin);
            s.Hotkeys.CaptureText = WithoutCaptureConflict(s.Hotkeys.CaptureText);
            s.Hotkeys.PauseRecording = WithoutCaptureConflict(s.Hotkeys.PauseRecording);
        }
        if (s.Hotkeys.RestoreClosedPinRevision < 1)
        {
            // Reopening a closed pin got its chord with new installations only. Give it to files written before
            // that once, unless the user had another key there or uses this chord for something else; Settings
            // writes the marker with any later choice, so a key cleared after this stays cleared.
            if (reopenKeyUnassigned && !s.Hotkeys.Uses(NewInstallDefaults.RestoreClosedPin))
                s.Hotkeys.RestoreClosedPin = NewInstallDefaults.RestoreClosedPin;
            s.Hotkeys.RestoreClosedPinRevision = 1;
        }
        if (migratedUnsafeHotkeys) warnings.Add(UiText.Get("Hotkey.Migrated"));

        if (!MyCapture.Core.GitHub.GitHubIssueImageUrl.TryNormalize(s.GitHub.IssueUrl, out string issueUrl))
        {
            warnings.Add(UiText.Get("Settings.GitHubIssueUrlInvalid"));
            s.GitHub.IssueUrl = MyCapture.Core.GitHub.GitHubIssueImageUrl.DefaultIssueUrl;
        }
        else
        {
            s.GitHub.IssueUrl = string.Equals(issueUrl, MyCapture.Core.GitHub.GitHubIssueImageUrl.LegacyDefaultIssueUrl, StringComparison.OrdinalIgnoreCase)
                ? MyCapture.Core.GitHub.GitHubIssueImageUrl.DefaultIssueUrl
                : issueUrl;
        }

        if (!Enum.IsDefined(s.General.AfterCapture)) s.General.AfterCapture = AfterCaptureAction.Editor;
        if (s.General.ShortcutHintsRevision < 1)
        {
            // Preserve the old field's migration for file compatibility. The independent
            // AlwaysShowShortcutHints defaults to false and never inherits this legacy value.
            s.General.ShowShortcutHints = true;
            s.General.ShortcutHintsRevision = 1;
        }
        if (!Enum.IsDefined(s.Capture.ColorFormat)) s.Capture.ColorFormat = ColorFormat.Hex;
        if (s.General.ThemeRevision < 1)
        {
            if (MyCapture.Core.Themes.AppThemeNames.Parse(s.General.Theme) == MyCapture.Core.Themes.AppTheme.Midnight)
                s.General.Theme = MyCapture.Core.Themes.AppThemeNames.Workspace;
            s.General.ThemeRevision = 1;
        }
        s.General.Theme = MyCapture.Core.Themes.AppThemeNames.ToSetting(
            MyCapture.Core.Themes.AppThemeNames.Parse(s.General.Theme));
        s.General.AccentColor = MyCapture.Core.Themes.AppAccentNames.ToSetting(
            MyCapture.Core.Themes.AppAccentNames.Parse(s.General.AccentColor));
        return migratedUnsafeHotkeys;
    }

    private static int ClampWithWarning(int value, int min, int max, string name, List<string> warnings)
    {
        int clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            warnings.Add(UiText.Format("Text_4FC883F8F1CA", name, value, clamped));
        }

        return clamped;
    }

    private static double ClampWithWarning(double value, double min, double max, string name, List<string> warnings)
    {
        // NaN would survive Math.Clamp comparisons unpredictably, so it is mapped
        // to the minimum explicitly.
        double sanitized = double.IsNaN(value) ? min : value;
        double clamped = Math.Clamp(sanitized, min, max);

        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            warnings.Add(UiText.Format("Text_4FC883F8F1CA", name, value, clamped));
        }

        return clamped;
    }
}
