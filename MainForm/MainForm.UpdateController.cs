using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Opt-in "new version available" notifications. A subtle, dismissible status-bar hint
/// (plus the About-page manual check) backed by <see cref="UpdateChecker"/>. Notify-only:
/// it never downloads or installs anything. All network failures are silent.
/// </summary>
public partial class MainForm
{
    private ToolStripButton? _updateLabel;
    private ToolStripButton? _updateDismissLabel;
    private bool _updateCheckInFlight;

    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// Shows or hides the status-bar update hint based on the current settings.
    /// Cheap and idempotent, so it is safe to call on every activation.
    /// </summary>
    internal void RefreshUpdateHint()
    {
        if (_updateLabel is null || _updateDismissLabel is null)
            return;
        if (_updateLabel.IsDisposed || _updateDismissLabel.IsDisposed)
            return;

        AppSettings s = AppSettings.Current;
        bool show = s.UpdateNotificationsEnabled
            && !string.IsNullOrWhiteSpace(s.LatestReleaseTag)
            && UpdateChecker.IsNewer(s.LatestReleaseTag, UpdateChecker.GetCurrentVersion())
            && !string.Equals(s.DismissedUpdateTag, s.LatestReleaseTag, StringComparison.OrdinalIgnoreCase);

        if (show)
        {
            _updateLabel.Text = string.Format(Localization.T("status_update_available"), s.LatestReleaseTag);
            _updateLabel.ToolTipText = Localization.T("status_update_tooltip");
            _updateLabel.Visible = true;
            _updateDismissLabel.Visible = true;
        }
        else
        {
            _updateLabel.Visible = false;
            _updateDismissLabel.Visible = false;
        }
    }

    /// <summary>
    /// Called on Shown/Activated: refreshes the hint and, when the user opted in and the
    /// last check is older than the interval, kicks off a throttled background check.
    /// </summary>
    internal void MaybeCheckForUpdates()
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
            return;

        RefreshUpdateHint();

        AppSettings s = AppSettings.Current;
        if (s.UpdateNotificationsEnabled && !_updateCheckInFlight
            && DateTime.UtcNow - s.LastUpdateCheckUtc >= UpdateCheckInterval)
        {
            _ = RunUpdateCheckAsync();
        }
    }

    private async Task RunUpdateCheckAsync()
    {
        _updateCheckInFlight = true;
        try
        {
            UpdateChecker.Result result = await UpdateChecker.CheckAsync();
            if (IsDisposed || Disposing)
                return;

            AppSettings s = AppSettings.Current;
            // Record the attempt (success or failure) so a flaky network cannot trigger
            // a check on every activation; the interval gates retries.
            s.LastUpdateCheckUtc = DateTime.UtcNow;
            if (result.Success)
            {
                s.LatestReleaseTag = result.LatestTag ?? string.Empty;
                s.LatestReleaseUrl = result.LatestUrl ?? string.Empty;
            }
            try { s.Save(); } catch (Exception ex) { Debug.WriteLine(ex); }

            RefreshUpdateHint();
        }
        finally
        {
            _updateCheckInFlight = false;
        }
    }

    internal void OpenLatestRelease()
    {
        string url = AppSettings.Current.LatestReleaseUrl;
        if (string.IsNullOrWhiteSpace(url))
            return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    internal void DismissUpdateHint()
    {
        AppSettings s = AppSettings.Current;
        // Remember the dismissal per version: a newer release will notify again.
        s.DismissedUpdateTag = s.LatestReleaseTag;
        try { s.Save(); } catch (Exception ex) { Debug.WriteLine(ex); }
        RefreshUpdateHint();
    }
}