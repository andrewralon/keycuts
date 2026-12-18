using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace keycuts.Common
{
    /// <summary>Where <see cref="AutoUpdater"/> is.</summary>
    public enum AutoUpdateState
    {
        /// <summary>Nothing to do, or the notice-only line (the setting is off, this copy can't install, or nothing newer).</summary>
        Idle,

        /// <summary>Fetching and checking <see cref="AutoUpdater.Version"/>.</summary>
        Downloading,

        /// <summary>Checked and waiting for a quiet moment: <see cref="AutoUpdater.Install"/>.</summary>
        Ready,

        /// <summary>This run couldn't download, check or start it (<see cref="AutoUpdater.Problem"/>), or the last start's install failed.</summary>
        Failed,

        /// <summary>The last run installed <see cref="AutoUpdater.Version"/>, which is now running.</summary>
        Installed
    }

    /// <summary>How the app comes back after an install.</summary>
    public enum UpdateRelaunch
    {
        /// <summary>It doesn't: the user quit.</summary>
        None,

        /// <summary>In the system tray or menu bar only, as it was (<see cref="AutoUpdater.BackgroundArgument"/>).</summary>
        Background,

        /// <summary>With its window, after "install now".</summary>
        Window
    }

    /// <summary>Downloads for the updater. Tests use a fake so they never touch the network.</summary>
    public interface IUpdateDownloader
    {
        /// <summary>A small text file (<c>SHA256SUMS.txt</c>). Throws <see cref="HttpRequestException"/>, <see cref="IOException"/> or <see cref="OperationCanceledException"/>.</summary>
        Task<string> GetTextAsync(string url, CancellationToken cancellationToken);

        /// <summary>Writes the file at <paramref name="url"/> to <paramref name="file"/>. Throws as <see cref="GetTextAsync"/> does.</summary>
        Task DownloadAsync(string url, string file, CancellationToken cancellationToken);
    }

    /// <summary>What one system installs and how (<see cref="WindowsUpdatePackage"/>, <see cref="MacUpdatePackage"/>). Tests use a fake.</summary>
    public interface IUpdatePackage
    {
        /// <summary>Why this copy can't install updates by itself (a portable or dev copy, an app it can't replace), or null when it can.</summary>
        string WhyNot { get; }

        /// <summary>The release file this copy installs, such as <c>keycuts-setup-x64.msi</c>.</summary>
        string AssetName { get; }

        /// <summary>
        /// Checks the downloaded file beyond its checksum (what it is, its signature, its version) and unpacks it into
        /// <paramref name="folder"/> if it needs to. Returns what <see cref="StartInstall"/> takes. Throws <see cref="UpdateRejectedException"/>.
        /// </summary>
        string Prepare(string download, Version version, string folder);

        /// <summary>
        /// Starts the helper that waits for this process to end, installs <paramref name="prepared"/>, writes its exit code to
        /// <paramref name="resultFile"/> and starts keycuts again as <paramref name="relaunch"/> says. Returns once it is started; the
        /// app then quits. Throws when the helper can't start.
        /// </summary>
        void StartInstall(string prepared, Version version, int processId, UpdateRelaunch relaunch, string resultFile);
    }

    /// <summary>A download that isn't what it should be. Its message finishes "Couldn't install 1.2.0: …".</summary>
    public class UpdateRejectedException : Exception
    {
        public UpdateRejectedException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Installs a newer release by itself (#369 Windows, #370 macOS) when Settings' Install updates automatically is on, which
    /// needs the daily check. After a check finds one, <see cref="PrepareAsync"/> downloads this system's file and
    /// <c>SHA256SUMS.txt</c> from the same release into a private folder, checks the file there, and has the package check what
    /// it is; the app calls <see cref="Install"/> at a quiet moment, which starts a helper, then quits. The next start reads how it
    /// went (<see cref="ReadLastRun"/>). A dismissed release, one marked with <see cref="NoAutoUpdateMarker"/>, one without this
    /// system's file, and one that failed before are never installed: the notice shows instead. Nothing is retried in the same
    /// run. Nothing here throws for a network, file or settings problem.
    /// </summary>
    public class AutoUpdater
    {
        /// <summary>In a release's notes, stops automatic installs of it: the kill switch for a bad release.</summary>
        public const string NoAutoUpdateMarker = "keycuts:no-auto-update";

        /// <summary>Starts keycuts in the tray or menu bar only, as after an install made while its window was hidden.</summary>
        public const string BackgroundArgument = "--background";

        public const string ChecksumsFileName = "SHA256SUMS.txt";

        public const string ResultFileName = "result";

        /// <summary>Starts without a result before an install counts as failed (the helper was killed, say at sign-out).</summary>
        public const int MaxAttempts = 2;

        public const string ChecksumMismatchProblem = "the download didn\u2019t match its checksum";

        public const string NoChecksumProblem = "the release has no checksum for it";

        public const string DownloadFailedProblem = "it couldn\u2019t be downloaded";

        public const string StartFailedProblem = "the installer couldn\u2019t start";

        public const string InstallFailedProblem = "the installer stopped";

        private readonly UpdateChecker checker;

        private readonly IReleaseSource source;

        private readonly IUpdateStateStore store;

        private readonly IUpdateDownloader downloader;

        private readonly IUpdatePackage package;

        private readonly int processId;

        // The release this run already tried, so a failure is never retried before the next start
        private Version tried;

        private string prepared;

        /// <param name="folder">Where downloads are kept, this user's only: <c>keycuts/updates</c> beside the run counts. Tests pass a temp folder.</param>
        /// <param name="processId">This process, which the helper waits for; null is the real one.</param>
        public AutoUpdater(UpdateChecker checker, IReleaseSource source, IUpdateStateStore store, IUpdateDownloader downloader,
            IUpdatePackage package, string folder, int? processId = null)
        {
            this.checker = checker ?? throw new ArgumentNullException(nameof(checker));
            this.source = source ?? throw new ArgumentNullException(nameof(source));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
            this.package = package ?? throw new ArgumentNullException(nameof(package));
            Folder = folder ?? throw new ArgumentNullException(nameof(folder));
            this.processId = processId ?? Environment.ProcessId;
        }

        /// <summary><c>keycuts/updates</c> in this user's local app data (Application Support on macOS).</summary>
        public static readonly string DefaultFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "keycuts", "updates");

        /// <summary>Raised on every change of <see cref="State"/>, on the thread that made it.</summary>
        public event EventHandler Changed;

        public string Folder { get; }

        public AutoUpdateState State { get; private set; }

        /// <summary>The release being downloaded, ready, installed or failed; null while <see cref="AutoUpdateState.Idle"/>.</summary>
        public Version Version { get; private set; }

        /// <summary>Why it failed, to follow "Couldn't install 1.2.0: "; null otherwise.</summary>
        public string Problem { get; private set; }

        /// <summary>Whether the setting and the daily check are both on.</summary>
        public bool IsEnabled
        {
            get { return checker.IsEnabled && UpdateChecker.Read(() => store.InstallUpdates, true); }
        }

        /// <summary>Why this copy can't install by itself, or null (<see cref="IUpdatePackage.WhyNot"/>).</summary>
        public string WhyNot
        {
            get
            {
                try
                {
                    return package.WhyNot;
                }
                catch (Exception e) when (IsFailure(e))
                {
                    return e.Message;
                }
            }
        }

        /// <summary>
        /// At start: what the install the last run started came to. The running version is the release's: installed. Otherwise
        /// the helper's exit code says it failed, or it never finished: tried again on a later quiet moment, up to
        /// <see cref="MaxAttempts"/> starts. A failed release is recorded and never installed by itself again. Clears old downloads.
        /// </summary>
        public void ReadLastRun()
        {
            var pending = UpdateChecker.Read(() => store.PendingUpdate, null);
            if (pending != null && UpdateChecker.TryParseVersion(pending.Value.Version, out var version))
            {
                var result = ReadResult(version);
                if (!UpdateChecker.IsNewer(version, checker.CurrentVersion))
                {
                    UpdateChecker.Write(() => store.PendingUpdate = null);
                    SetState(AutoUpdateState.Installed, version, null);
                }
                else if (result != null || pending.Value.Attempts >= MaxAttempts)
                {
                    UpdateChecker.Write(() =>
                    {
                        store.PendingUpdate = null;
                        store.FailedUpdate = version.ToString(3);
                    });
                    tried = version;
                    SetState(AutoUpdateState.Failed, version, result == null ? InstallFailedProblem : InstallFailedProblem + " (" + result + ")");
                }
            }

            ClearDownloads(keep: null);
        }

        /// <summary>
        /// When the setting is on, this copy can install, and the check knows a newer release that isn't dismissed, failed or marked
        /// <see cref="NoAutoUpdateMarker"/>: downloads it, checks it, and becomes <see cref="AutoUpdateState.Ready"/>. Once per release
        /// per run. Returns whether it is ready.
        /// </summary>
        public async Task<bool> PrepareAsync(CancellationToken cancellationToken = default)
        {
            if (State == AutoUpdateState.Downloading || State == AutoUpdateState.Ready)
            {
                return State == AutoUpdateState.Ready;
            }

            var notice = checker.GetNotice();
            if (notice == null || !IsEnabled || WhyNot != null || notice.Latest.Equals(tried) ||
                notice.Latest.ToString(3) == UpdateChecker.Read(() => store.FailedUpdate, null))
            {
                return false;
            }

            var version = notice.Latest;
            tried = version;

            LatestRelease release;
            try
            {
                release = await source.GetLatestAsync(cancellationToken);
            }
            catch (Exception e) when (IsFailure(e))
            {
                return false;
            }

            // The release must still be the one the check saw, carry this system's file and its checksum, and not be held back
            var asset = release?.FindAsset(package.AssetName);
            var sums = release?.FindAsset(ChecksumsFileName);
            if (release == null || !UpdateChecker.TryParseTag(release.Tag, out var tagged) || !tagged.Equals(version) ||
                asset == null || sums == null || release.Notes.Contains(NoAutoUpdateMarker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            SetState(AutoUpdateState.Downloading, version, null);
            var folder = Path.Combine(Folder, version.ToString(3));
            try
            {
                ClearDownloads(keep: null);
                Directory.CreateDirectory(folder);

                var expected = FindChecksum(await downloader.GetTextAsync(sums.Url, cancellationToken), asset.Name);
                if (expected == null)
                {
                    return Fail(version, NoChecksumProblem, record: true);
                }

                var file = Path.Combine(folder, asset.Name);
                await downloader.DownloadAsync(asset.Url, file, cancellationToken);

                // The same file is checked here and then installed, in a folder only this user can write
                var actual = await Task.Run(() => Sha256(file), cancellationToken);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(file);
                    return Fail(version, ChecksumMismatchProblem, record: true);
                }

                prepared = await Task.Run(() => package.Prepare(file, version, folder), cancellationToken);
            }
            catch (UpdateRejectedException e)
            {
                return Fail(version, e.Message, record: true);
            }
            catch (Exception e) when (IsFailure(e))
            {
                // The network may be back at the next start
                return Fail(version, DownloadFailedProblem, record: false);
            }

            SetState(AutoUpdateState.Ready, version, null);
            return true;
        }

        /// <summary>
        /// Installs the <see cref="AutoUpdateState.Ready"/> release: records it, starts the helper, then calls <paramref name="quit"/>,
        /// in that order, since the helper waits for this process to end. False, and no quit, when nothing is ready or the helper
        /// couldn't start (then <see cref="AutoUpdateState.Failed"/>, and the version is recorded so it isn't tried again).
        /// </summary>
        public bool Install(UpdateRelaunch relaunch, Action quit)
        {
            if (State != AutoUpdateState.Ready || prepared == null)
            {
                return false;
            }

            var version = Version;
            var text = version.ToString(3);
            var folder = Path.Combine(Folder, text);
            var resultFile = Path.Combine(folder, ResultFileName);
            try
            {
                TryDelete(resultFile);
                var before = UpdateChecker.Read(() => store.PendingUpdate, null);
                var attempts = before?.Version == text ? before.Value.Attempts + 1 : 1;
                store.PendingUpdate = (text, attempts);
                package.StartInstall(prepared, version, processId, relaunch, resultFile);
                // Once: the helper is on its way
                prepared = null;
            }
            catch (Exception e) when (IsFailure(e) || e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
            {
                UpdateChecker.Write(() =>
                {
                    store.PendingUpdate = null;
                    store.FailedUpdate = text;
                });
                Fail(version, StartFailedProblem, record: false);
                return false;
            }

            quit?.Invoke();
            return true;
        }

        /// <summary>The setting was turned off: a download in hand is dropped, and the notice shows again.</summary>
        public void Cancel()
        {
            if (State == AutoUpdateState.Ready)
            {
                prepared = null;
                tried = null;
                ClearDownloads(keep: null);
                SetState(AutoUpdateState.Idle, null, null);
            }
        }

        /// <summary>The checksum <c>SHA256SUMS.txt</c> gives for <paramref name="name"/> (<c>&lt;hex&gt;  &lt;name&gt;</c>, or <c>*name</c> for binary mode), or null.</summary>
        public static string FindChecksum(string sums, string name)
        {
            foreach (var raw in (sums ?? string.Empty).Split('\n'))
            {
                var line = raw.Trim();
                var space = line.IndexOf(' ');
                if (space != 64)
                {
                    continue;
                }

                var file = line.Substring(space).TrimStart(' ', '*');
                var hash = line.Substring(0, 64);
                if (file == name && IsHex(hash))
                {
                    return hash.ToLowerInvariant();
                }
            }

            return null;
        }

        public static string Sha256(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        private bool Fail(Version version, string problem, bool record)
        {
            if (record)
            {
                UpdateChecker.Write(() => store.FailedUpdate = version.ToString(3));
            }

            prepared = null;
            SetState(AutoUpdateState.Failed, version, problem);
            return false;
        }

        /// <summary>The helper's exit code when it wrote one that isn't success (0; 3010 and 1641 are an MSI's success with a restart), else null.</summary>
        private string ReadResult(Version version)
        {
            try
            {
                var file = Path.Combine(Folder, version.ToString(3), ResultFileName);
                if (!File.Exists(file))
                {
                    return null;
                }

                var code = File.ReadAllText(file).Trim();
                return code == "0" || code == "3010" || code == "1641" ? null : code;
            }
            catch (Exception e) when (IsFailure(e))
            {
                return null;
            }
        }

        private void ClearDownloads(string keep)
        {
            try
            {
                if (!Directory.Exists(Folder))
                {
                    return;
                }

                foreach (var folder in Directory.GetDirectories(Folder))
                {
                    if (keep == null || !string.Equals(Path.GetFileName(folder), keep, StringComparison.Ordinal))
                    {
                        Directory.Delete(folder, true);
                    }
                }
            }
            catch (Exception e) when (IsFailure(e))
            {
                // Left for the next start
            }
        }

        private void SetState(AutoUpdateState state, Version version, string problem)
        {
            State = state;
            Version = version;
            Problem = problem;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private static bool IsHex(string text)
        {
            foreach (var c in text)
            {
                if (!Uri.IsHexDigit(c))
                {
                    return false;
                }
            }

            return true;
        }

        private static void TryDelete(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (IsFailure(e))
            {
            }
        }

        private static bool IsFailure(Exception e)
        {
            return e is HttpRequestException || e is OperationCanceledException || e is IOException || e is UnauthorizedAccessException ||
                e is System.Security.SecurityException || e is InvalidDataException || e is System.Text.Json.JsonException ||
                e is PlatformNotSupportedException || e is NotSupportedException;
        }
    }
}
