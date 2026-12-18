using System;
using keycuts.Common;

namespace keycuts.GUI.ViewModels
{
    /// <summary>
    /// Install updates automatically (#369, #370; mockup auto-update-settings-v1): the toggle under Check for updates daily, which it
    /// needs, and the Version line following the automatic update: downloading, ready (install now), failed (download), installed.
    /// </summary>
    public partial class SettingsViewModel
    {
        public const string DownloadingFormat = "Downloading keycuts {0}\u2026";

        public const string ReadyToInstallFormat = "keycuts {0} installs when you close this window.";

        public const string InstalledFormat = "Updated to {0}.";

        public const string InstallFailedFormat = "Couldn\u2019t install {0}: {1}.";

        private bool installUpdates;

        private AutoUpdater? autoUpdate;

        private Func<UpdateRelaunch, bool>? installUpdate;

        private string updateLinkText = UpdateNoticeViewModel.DownloadText;

        private bool hasUpdateLink;

        private bool hasUpdateProblem;

        /// <summary>The app's automatic updater, shared with the footer; null leaves the Version line notice-only, as tests want.</summary>
        public AutoUpdater? AutoUpdate
        {
            get { return autoUpdate; }
            init
            {
                autoUpdate = value;
                RefreshUpdateStatus();
            }
        }

        /// <summary>The app's install-and-quit, behind install now; null hides it.</summary>
        public Func<UpdateRelaunch, bool>? InstallUpdate
        {
            get { return installUpdate; }
            init
            {
                installUpdate = value;
                RefreshUpdateStatus();
            }
        }

        /// <summary>Install a newer release by itself. Stored at once; the footer then starts or drops the download (<see cref="Stored"/>).</summary>
        public bool InstallUpdates
        {
            get { return installUpdates; }
            set
            {
                if (SetProperty(ref installUpdates, value))
                {
                    Store();
                    RefreshUpdateStatus();
                }
            }
        }

        /// <summary>It installs what the daily check finds, so it is dimmed while that is off.</summary>
        public bool IsInstallUpdatesEnabled
        {
            get { return checkForUpdates; }
        }

        /// <summary>The Version line's link: download, or install now while one is ready.</summary>
        public string UpdateLinkText
        {
            get { return updateLinkText; }
            private set { SetProperty(ref updateLinkText, value); }
        }

        /// <summary>The Version line says a failure (shown as an error).</summary>
        public bool HasUpdateProblem
        {
            get { return hasUpdateProblem; }
            private set { SetProperty(ref hasUpdateProblem, value); }
        }

        /// <summary>
        /// The Version line from the last check (<see cref="updateResult"/>) and the automatic update. The shell calls it when the
        /// updater moves on while this screen is open.
        /// </summary>
        public void RefreshUpdateStatus()
        {
            var auto = autoUpdate;
            string? link = null;
            var problem = false;
            string text;

            if (checking)
            {
                text = CheckingForUpdatesMessage;
            }
            else if (auto?.State == AutoUpdateState.Ready && InstallUpdate != null)
            {
                text = string.Format(ReadyToInstallFormat, auto.Version!.ToString(3));
                link = UpdateNoticeViewModel.InstallNowText;
            }
            else if (auto?.State == AutoUpdateState.Downloading)
            {
                text = string.Format(DownloadingFormat, auto.Version!.ToString(3));
            }
            else if (auto?.State == AutoUpdateState.Failed)
            {
                text = string.Format(InstallFailedFormat, auto.Version!.ToString(3), auto.Problem);
                link = UpdateNoticeViewModel.DownloadText;
                problem = true;
            }
            else if (updateResult == null)
            {
                text = auto?.State == AutoUpdateState.Installed ? string.Format(InstalledFormat, auto.Version!.ToString(3)) : string.Empty;
            }
            else if (updateResult.Status == UpdateStatus.Available)
            {
                // A copy that can't install by itself says why, while the setting would have it do so
                var whyNot = auto != null && installUpdates && checkForUpdates ? auto.WhyNot : null;
                text = UpdateNoticeViewModel.FormatAvailable(updateResult.Latest) + (whyNot == null ? string.Empty : ". " + whyNot);
                link = UpdateNoticeViewModel.DownloadText;
            }
            else if (updateResult.Status == UpdateStatus.UpToDate)
            {
                text = auto?.State == AutoUpdateState.Installed ? string.Format(InstalledFormat, auto.Version!.ToString(3)) : UpToDateMessage;
            }
            else
            {
                text = UpdateCheckFailedMessage;
            }

            UpdateStatusText = text;
            UpdateLinkText = link ?? UpdateNoticeViewModel.DownloadText;
            HasUpdateProblem = problem;
            if (hasUpdateLink != (link != null))
            {
                hasUpdateLink = link != null;
                OnPropertyChanged(nameof(IsUpdateAvailable));
            }

            DownloadUpdateCommand.RaiseCanExecuteChanged();
        }

        private void FollowUpdateLink()
        {
            if (autoUpdate?.State == AutoUpdateState.Ready && InstallUpdate != null)
            {
                InstallUpdate(UpdateRelaunch.Window);
            }
            else if (autoUpdate?.State == AutoUpdateState.Failed)
            {
                openUrl(UpdateNoticeViewModel.ReleasePage(autoUpdate.Version!));
            }
            else if (updateResult?.Status == UpdateStatus.Available)
            {
                openUrl(updateResult.ReleaseUrl);
            }
        }
    }
}
