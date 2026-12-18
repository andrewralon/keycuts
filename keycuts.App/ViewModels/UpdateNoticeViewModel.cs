using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using keycuts.Common;
using keycuts.GUI.Mvvm;

namespace keycuts.GUI.ViewModels
{
    /// <summary>
    /// The quiet line in the footer of both screens (#171, #205), and what drives automatic updates (#369, #370) for the app.
    /// Without an install in hand it says a newer release is out: "keycuts 1.2.0 is available · download", where download opens
    /// the release page and dismissing hides it until a newer release. With <see cref="AutoUpdate"/> it also says "keycuts 1.2.0 is
    /// ready · install now" once one is downloaded and checked, "Updated to 1.2.0 · what's new" after one installed, and
    /// "Couldn't install keycuts 1.2.0 · download" when one failed. Every <see cref="Refresh"/> starts a download when the
    /// setting is on, or drops one when it was turned off.
    /// </summary>
    public class UpdateNoticeViewModel : ObservableObject
    {
        public const string AvailableFormat = "keycuts {0} is available";

        public const string ReadyFormat = "keycuts {0} is ready";

        public const string InstalledFormat = "Updated to {0}";

        public const string FailedFormat = "Couldn\u2019t install keycuts {0}";

        public const string DownloadText = "download";

        public const string InstallNowText = "install now";

        public const string WhatsNewText = "what\u2019s new";

        private readonly Action<string> openUrl;

        private UpdateCheckResult? notice;

        // The installed or failed line was closed: hidden for this run
        private bool autoLineDismissed;

        /// <param name="openUrl">Opens the release page in the browser; tests pass a fake.</param>
        /// <param name="autoUpdate">Installs newer releases by itself (#369); null is the notice-only line.</param>
        /// <param name="install">Installs the ready release and quits (the app's); true when it did. Null hides install now.</param>
        public UpdateNoticeViewModel(UpdateChecker checker, Action<string>? openUrl = null, AutoUpdater? autoUpdate = null,
            Func<UpdateRelaunch, bool>? install = null)
        {
            Checker = checker ?? throw new ArgumentNullException(nameof(checker));
            this.openUrl = openUrl ?? OpenInBrowser;
            AutoUpdate = autoUpdate;
            Install = install;

            DownloadCommand = new RelayCommand(FollowLink, () => IsVisible);
            DismissCommand = new RelayCommand(Dismiss, () => CanDismiss);

            if (autoUpdate != null)
            {
                autoUpdate.Changed += (sender, e) => Update();
            }
        }

        /// <summary>Shared with Settings, whose Check now stores what it finds here too.</summary>
        public UpdateChecker Checker { get; }

        /// <summary>Shared with Settings, whose Version line follows it.</summary>
        public AutoUpdater? AutoUpdate { get; }

        /// <summary>The app's install-and-quit, shared with Settings' install now.</summary>
        public Func<UpdateRelaunch, bool>? Install { get; }

        /// <summary>The line's link: download, install now or what's new.</summary>
        public RelayCommand DownloadCommand { get; }

        public RelayCommand DismissCommand { get; }

        public bool IsVisible
        {
            get { return Message.Length > 0; }
        }

        public string Message
        {
            get
            {
                switch (AutoState)
                {
                    case AutoUpdateState.Ready:
                        return Install == null ? string.Empty : string.Format(ReadyFormat, AutoUpdate!.Version.ToString(3));
                    case AutoUpdateState.Installed:
                        return autoLineDismissed ? string.Empty : string.Format(InstalledFormat, AutoUpdate!.Version.ToString(3));
                    case AutoUpdateState.Failed:
                        return autoLineDismissed ? string.Empty : string.Format(FailedFormat, AutoUpdate!.Version.ToString(3));
                    case AutoUpdateState.Downloading:
                        // Quiet work: nothing to do yet
                        return string.Empty;
                    default:
                        return notice == null ? string.Empty : FormatAvailable(notice.Latest);
                }
            }
        }

        /// <summary>The link's text: download, install now, or what's new.</summary>
        public string LinkText
        {
            get
            {
                switch (AutoState)
                {
                    case AutoUpdateState.Ready:
                        return InstallNowText;
                    case AutoUpdateState.Installed:
                        return WhatsNewText;
                    default:
                        return DownloadText;
                }
            }
        }

        /// <summary>What a screen reader calls the link: "download keycuts 1.2.0", starting with its visible label.</summary>
        public string DownloadName
        {
            get
            {
                var version = AutoState == AutoUpdateState.Idle ? notice?.Latest : AutoUpdate?.Version;
                return !IsVisible || version == null ? string.Empty : LinkText + " " + Runner.AppName + " " + version.ToString(3);
            }
        }

        /// <summary>A ready install can't be dismissed: it happens anyway once the window is closed.</summary>
        public bool CanDismiss
        {
            get { return IsVisible && AutoState != AutoUpdateState.Ready; }
        }

        private AutoUpdateState AutoState
        {
            get { return AutoUpdate?.State ?? AutoUpdateState.Idle; }
        }

        public static string FormatAvailable(Version latest)
        {
            return string.Format(AvailableFormat, latest.ToString(3));
        }

        /// <summary>The page of a release: its tag's, under this repository.</summary>
        public static string ReleasePage(Version version)
        {
            return "https://github.com/andrewralon/keycuts/releases/tag/v" + version.ToString(3);
        }

        /// <summary>
        /// Shows what an earlier check found, then checks GitHub if a day has passed (off the UI thread) and shows that.
        /// Never throws for a network or registry problem; the line just doesn't appear.
        /// </summary>
        public async Task CheckOnStartupAsync(CancellationToken cancellationToken = default)
        {
            Refresh();

            if (await Task.Run(() => Checker.CheckOnStartupAsync(cancellationToken), cancellationToken))
            {
                Refresh();
            }
        }

        /// <summary>
        /// Reads the stored state again: after Settings (the toggles, or a Check now) and after a check. Then starts the download
        /// when the setting is on, or drops one in hand when it was turned off.
        /// </summary>
        public void Refresh()
        {
            notice = Checker.GetNotice();
            Update();

            if (AutoUpdate == null)
            {
                return;
            }

            if (AutoUpdate.IsEnabled)
            {
                _ = PrepareAsync(AutoUpdate);
            }
            else
            {
                AutoUpdate.Cancel();
            }
        }

        private static async Task PrepareAsync(AutoUpdater autoUpdate)
        {
            try
            {
                await autoUpdate.PrepareAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("keycuts: couldn't prepare the update: " + ex.Message);
            }
        }

        private void FollowLink()
        {
            switch (AutoState)
            {
                case AutoUpdateState.Ready:
                    Install?.Invoke(UpdateRelaunch.Window);
                    break;
                case AutoUpdateState.Installed:
                case AutoUpdateState.Failed:
                    openUrl(ReleasePage(AutoUpdate!.Version));
                    break;
                default:
                    if (notice != null)
                    {
                        openUrl(notice.ReleaseUrl);
                    }

                    break;
            }
        }

        private void Dismiss()
        {
            if (AutoState == AutoUpdateState.Installed || AutoState == AutoUpdateState.Failed)
            {
                autoLineDismissed = true;
            }
            else if (notice != null)
            {
                Checker.Dismiss(notice.Latest);
                notice = null;
            }

            Update();
        }

        private void Update()
        {
            OnPropertyChanged(nameof(IsVisible));
            OnPropertyChanged(nameof(Message));
            OnPropertyChanged(nameof(LinkText));
            OnPropertyChanged(nameof(DownloadName));
            OnPropertyChanged(nameof(CanDismiss));
            DownloadCommand.RaiseCanExecuteChanged();
            DismissCommand.RaiseCanExecuteChanged();
        }

        /// <summary>Opens the page in the default browser. A browser that won't start is ignored: there's nothing else to offer.</summary>
        public static void OpenInBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception e) when (e is Win32Exception || e is InvalidOperationException)
            {
                Debug.WriteLine("keycuts: couldn't open " + url + ": " + e.Message);
            }
        }
    }
}
