#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using keycuts.Common;
using Xunit;

namespace keycuts.Tests
{
    /// <summary>
    /// Automatic updates (#369, #370) with no network, settings or installs: the release source, the state, the downloader and the
    /// installer are fakes, and downloads go to a temp folder. The running version is 1.1.1; the release is 1.2.0.
    /// </summary>
    public class AutoUpdaterTests : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "keycuts-tests-" + Guid.NewGuid().ToString("N"));

        private readonly FakeReleaseSource source = new FakeReleaseSource();

        private readonly FakeUpdateState state = new FakeUpdateState();

        private readonly FakeDownloader downloader = new FakeDownloader();

        private readonly FakePackage package = new FakePackage();

        public void Dispose()
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }

        private AutoUpdater NewUpdater(string current = "1.1.1.0")
        {
            var checker = UpdateFakes.Checker(source, state, current);
            return new AutoUpdater(checker, source, state, downloader, package, folder, processId: 4242);
        }

        /// <summary>A check saw 1.2.0, as the startup check would have stored it.</summary>
        private void Seen(string version = "1.2.0")
        {
            state.LatestReleaseSeen = (version, "https://github.com/andrewralon/keycuts/releases/tag/v" + version);
        }

        private async Task<AutoUpdater> ReadyUpdater()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader);
            source.Next = () => release;
            Seen();
            var updater = NewUpdater();
            Assert.True(await updater.PrepareAsync());
            return updater;
        }

        [Fact]
        public async Task SettingOn_DownloadsChecksAndIsReady_ThenInstallsOnce()
        {
            var updater = await ReadyUpdater();

            Assert.Equal(AutoUpdateState.Ready, updater.State);
            Assert.Equal(new Version(1, 2, 0), updater.Version);
            Assert.Equal(new[] { "prepare keycuts-setup-x64.msi" }, package.Log);
            // The checksum list is read before the installer, both from the release
            Assert.Equal(new[] { UpdateFakes.SumsUrl, UpdateFakes.MsiUrl }, downloader.Requested);

            Assert.True(updater.Install(UpdateRelaunch.Background, () => package.Log.Add("quit")));
            // Once: a second quiet moment before the app is gone starts nothing
            Assert.False(updater.Install(UpdateRelaunch.Background, () => package.Log.Add("quit")));
            Assert.Single(package.Log, entry => entry.StartsWith("start", StringComparison.Ordinal));
            Assert.Equal(("1.2.0", 1), state.PendingUpdate);
            Assert.Equal(4242, package.Started!.Value.ProcessId);
            Assert.Equal(Path.Combine(folder, "1.2.0", "keycuts-setup-x64.msi"), package.Started.Value.Prepared);
        }

        [Fact]
        public async Task Install_StartsTheHelperBeforeQuitting()
        {
            var updater = await ReadyUpdater();

            Assert.True(updater.Install(UpdateRelaunch.Window, () => package.Log.Add("quit")));

            Assert.Equal(new[] { "prepare keycuts-setup-x64.msi", "start Window", "quit" }, package.Log);
        }

        [Fact]
        public async Task SettingOff_DoesNothing()
        {
            state.Install = false;
            source.Next = () => UpdateFakes.ReleaseWithInstaller(downloader);
            Seen();
            var updater = NewUpdater();

            Assert.False(updater.IsEnabled);
            Assert.False(await updater.PrepareAsync());
            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.Empty(downloader.Requested);
            Assert.Equal(0, source.Calls);
            Assert.False(updater.Install(UpdateRelaunch.Background, () => throw new InvalidOperationException("no quit")));
        }

        [Fact]
        public async Task TheDailyCheckOff_DoesNothing_SinceItNeedsTheCheck()
        {
            state.Enabled = false;
            source.Next = () => UpdateFakes.ReleaseWithInstaller(downloader);
            Seen();

            Assert.False(await NewUpdater().PrepareAsync());
            Assert.Empty(downloader.Requested);
        }

        [Fact]
        public async Task NothingNewer_DoesNothing()
        {
            source.Next = () => UpdateFakes.ReleaseWithInstaller(downloader);
            Seen("1.1.1");

            Assert.False(await NewUpdater().PrepareAsync());
            Assert.Equal(0, source.Calls);
        }

        [Fact]
        public async Task ADismissedRelease_IsNotInstalled()
        {
            source.Next = () => UpdateFakes.ReleaseWithInstaller(downloader);
            Seen();
            state.DismissedRelease = "1.2.0";

            Assert.False(await NewUpdater().PrepareAsync());
            Assert.Empty(downloader.Requested);
        }

        [Fact]
        public async Task AChecksumMismatch_FailsWithoutInstalling_AndIsNeverTriedAgain()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader);
            downloader.Files[UpdateFakes.MsiUrl] = new byte[] { 0xD0, 0xCF, 9, 9, 9 };
            source.Next = () => release;
            Seen();
            var updater = NewUpdater();

            Assert.False(await updater.PrepareAsync());

            Assert.Equal(AutoUpdateState.Failed, updater.State);
            Assert.Equal(AutoUpdater.ChecksumMismatchProblem, updater.Problem);
            Assert.Empty(package.Log);
            Assert.False(File.Exists(Path.Combine(folder, "1.2.0", "keycuts-setup-x64.msi")));
            Assert.Equal("1.2.0", state.FailedUpdate);
            Assert.False(updater.Install(UpdateRelaunch.Background, () => throw new InvalidOperationException("no quit")));

            // Not on a later start either
            var later = NewUpdater();
            Assert.False(await later.PrepareAsync());
            Assert.Equal(AutoUpdateState.Idle, later.State);
        }

        [Fact]
        public async Task NoChecksumForThisFile_Fails()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader, sumsFor: "something-else.msi");
            source.Next = () => release;
            Seen();
            var updater = NewUpdater();

            Assert.False(await updater.PrepareAsync());
            Assert.Equal(AutoUpdater.NoChecksumProblem, updater.Problem);
            Assert.DoesNotContain(UpdateFakes.MsiUrl, downloader.Requested);
        }

        [Fact]
        public async Task ADownloadFailure_FailsForThisRunOnly_WithNoRetryLoop()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader);
            source.Next = () => release;
            Seen();
            downloader.Failure = new HttpRequestException("offline");
            var updater = NewUpdater();

            Assert.False(await updater.PrepareAsync());
            Assert.Equal(AutoUpdateState.Failed, updater.State);
            Assert.Equal(AutoUpdater.DownloadFailedProblem, updater.Problem);

            // The same run never asks again; the next start may, since the network may be back
            downloader.Failure = null;
            Assert.False(await updater.PrepareAsync());
            Assert.Single(downloader.Requested);
            Assert.True(string.IsNullOrEmpty(state.FailedUpdate));
            Assert.True(await NewUpdater().PrepareAsync());
        }

        [Fact]
        public async Task APackageThatRejectsTheDownload_Fails_AndRecordsIt()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader);
            source.Next = () => release;
            Seen();
            package.Reject = "its signature isn\u2019t valid";
            var updater = NewUpdater();

            Assert.False(await updater.PrepareAsync());
            Assert.Equal("its signature isn\u2019t valid", updater.Problem);
            Assert.Equal("1.2.0", state.FailedUpdate);
        }

        [Fact]
        public async Task AReleaseMarkedNoAutoUpdate_IsNotInstalled_TheNoticeStays()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader, notes: "Bad build.\n<!-- keycuts:no-auto-update -->");
            source.Next = () => release;
            Seen();
            var updater = NewUpdater();

            Assert.False(await updater.PrepareAsync());
            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.Empty(downloader.Requested);
            Assert.NotNull(UpdateFakes.Checker(source, state).GetNotice());
        }

        [Fact]
        public async Task AReleaseWithoutThisSystemsFile_IsNotInstalled()
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader);
            source.Next = () => release;
            Seen();
            package.AssetName = "keycuts-mac-arm64.zip";

            Assert.False(await NewUpdater().PrepareAsync());
            Assert.Empty(downloader.Requested);
        }

        [Fact]
        public async Task ANewerReleaseThanTheCheckSaw_WaitsForTheNextCheck()
        {
            source.Next = () => FakeReleaseSource.Release("v1.3.0");
            Seen();

            Assert.False(await NewUpdater().PrepareAsync());
            Assert.Empty(downloader.Requested);
        }

        [Fact]
        public async Task ACopyThatCantInstall_DoesNothing()
        {
            source.Next = () => UpdateFakes.ReleaseWithInstaller(downloader);
            Seen();
            package.WhyNot = "Only the installed keycuts updates itself.";
            var updater = NewUpdater();

            Assert.Equal(package.WhyNot, updater.WhyNot);
            Assert.False(await updater.PrepareAsync());
            Assert.Empty(downloader.Requested);
        }

        [Fact]
        public async Task AHelperThatWontStart_Fails_AndDoesntQuit()
        {
            var updater = await ReadyUpdater();
            package.StartFailure = new IOException("no PowerShell");

            Assert.False(updater.Install(UpdateRelaunch.Background, () => throw new InvalidOperationException("no quit")));
            Assert.Equal(AutoUpdateState.Failed, updater.State);
            Assert.Equal(AutoUpdater.StartFailedProblem, updater.Problem);
            Assert.Null(state.PendingUpdate);
            Assert.Equal("1.2.0", state.FailedUpdate);
        }

        [Fact]
        public async Task Cancel_DropsAReadyDownload()
        {
            var updater = await ReadyUpdater();

            updater.Cancel();

            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.False(Directory.Exists(Path.Combine(folder, "1.2.0")));
            Assert.False(updater.Install(UpdateRelaunch.Background, () => throw new InvalidOperationException("no quit")));
        }

        #region The next start

        [Fact]
        public void NextStart_OnTheNewVersion_SaysItInstalled()
        {
            state.PendingUpdate = ("1.2.0", 1);
            var updater = NewUpdater("1.2.0.0");

            updater.ReadLastRun();

            Assert.Equal(AutoUpdateState.Installed, updater.State);
            Assert.Equal(new Version(1, 2, 0), updater.Version);
            Assert.Null(state.PendingUpdate);
        }

        [Fact]
        public void NextStart_StillOld_WithAFailedResult_SaysItFailed_AndNeverTriesItAgain()
        {
            state.PendingUpdate = ("1.2.0", 1);
            Directory.CreateDirectory(Path.Combine(folder, "1.2.0"));
            File.WriteAllText(Path.Combine(folder, "1.2.0", AutoUpdater.ResultFileName), "1603\r\n");
            var updater = NewUpdater();

            updater.ReadLastRun();

            Assert.Equal(AutoUpdateState.Failed, updater.State);
            Assert.Equal(AutoUpdater.InstallFailedProblem + " (1603)", updater.Problem);
            Assert.Equal("1.2.0", state.FailedUpdate);
            Assert.Null(state.PendingUpdate);
            // Its downloads are gone
            Assert.False(Directory.Exists(Path.Combine(folder, "1.2.0")));
        }

        [Theory]
        [InlineData("0")]
        [InlineData("3010")]
        public void NextStart_StillOld_WithASuccessCodeOrNoResult_TriesAgain(string code)
        {
            state.PendingUpdate = ("1.2.0", 1);
            Directory.CreateDirectory(Path.Combine(folder, "1.2.0"));
            File.WriteAllText(Path.Combine(folder, "1.2.0", AutoUpdater.ResultFileName), code);
            var updater = NewUpdater();

            updater.ReadLastRun();

            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.Equal(("1.2.0", 1), state.PendingUpdate);
            Assert.True(string.IsNullOrEmpty(state.FailedUpdate));
        }

        [Fact]
        public void NextStart_AfterTheLastAttemptNeverFinished_SaysItFailed()
        {
            state.PendingUpdate = ("1.2.0", AutoUpdater.MaxAttempts);
            var updater = NewUpdater();

            updater.ReadLastRun();

            Assert.Equal(AutoUpdateState.Failed, updater.State);
            Assert.Equal("1.2.0", state.FailedUpdate);
        }

        [Fact]
        public async Task ASecondInstallOfTheSameRelease_CountsAnotherAttempt()
        {
            state.PendingUpdate = ("1.2.0", 1);
            var updater = await ReadyUpdater();

            Assert.True(updater.Install(UpdateRelaunch.Background, null!));

            Assert.Equal(("1.2.0", 2), state.PendingUpdate);
        }

        [Fact]
        public void NothingPending_ChangesNothing()
        {
            var updater = NewUpdater();

            updater.ReadLastRun();

            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.Equal(0, state.Writes);
        }

        #endregion The next start

        #region Checksums

        [Fact]
        public void FindChecksum_ReadsSha256sumLines_TextAndBinaryMode()
        {
            var a = new string('a', 64);
            var b = new string('B', 64);
            var sums = a + "  keycuts-setup-x64.msi\r\n" + b + " *keycuts-mac-arm64.zip\n";

            Assert.Equal(a, AutoUpdater.FindChecksum(sums, "keycuts-setup-x64.msi"));
            Assert.Equal(b.ToLowerInvariant(), AutoUpdater.FindChecksum(sums, "keycuts-mac-arm64.zip"));
            Assert.Null(AutoUpdater.FindChecksum(sums, "keycuts-setup-x64"));
            Assert.Null(AutoUpdater.FindChecksum("xyz  keycuts-setup-x64.msi", "keycuts-setup-x64.msi"));
            Assert.Null(AutoUpdater.FindChecksum(new string('g', 64) + "  keycuts-setup-x64.msi", "keycuts-setup-x64.msi"));
        }

        #endregion Checksums

        #region The stored values

        [Fact]
        public void TheStoredValues_RoundTrip_InTheSettingsFile()
        {
            var backend = new JsonSettingsBackend(Path.Combine(folder, "settings.json"));
            var store = new RegistryUpdateStateStore(backend);

            Assert.True(store.InstallUpdates);
            Assert.Null(store.PendingUpdate);

            backend.WriteDword(RegistryStuff.InstallUpdatesKeyName, 0);
            store.PendingUpdate = ("1.2.0", 2);
            store.FailedUpdate = "1.1.9";

            var reread = new RegistryUpdateStateStore(new JsonSettingsBackend(Path.Combine(folder, "settings.json")));
            Assert.False(reread.InstallUpdates);
            Assert.Equal(("1.2.0", 2), reread.PendingUpdate);
            Assert.Equal("1.1.9", reread.FailedUpdate);

            reread.PendingUpdate = null;
            Assert.Null(new RegistryUpdateStateStore(new JsonSettingsBackend(Path.Combine(folder, "settings.json"))).PendingUpdate);
        }

        [Fact]
        public void TheStoredValues_RoundTrip_AsTheRegistryWouldHoldThem()
        {
            var backend = new MemoryBackend();
            var store = new RegistryUpdateStateStore(backend);

            store.PendingUpdate = ("1.2.0", 1);
            store.FailedUpdate = "1.1.9";

            // A string, a DWORD and a string, as HKCU holds them
            Assert.Equal("1.2.0", backend.Values[RegistryStuff.PendingUpdateKeyName]);
            Assert.Equal(1, backend.Values[RegistryStuff.UpdateAttemptsKeyName]);
            Assert.Equal("1.1.9", backend.Values[RegistryStuff.FailedUpdateKeyName]);
            Assert.True(store.InstallUpdates);
            backend.Values[RegistryStuff.InstallUpdatesKeyName] = 0;
            Assert.False(store.InstallUpdates);
        }

        private sealed class MemoryBackend : ISettingsBackend
        {
            public Dictionary<string, object> Values { get; } = new Dictionary<string, object>();

            public object Read(string name)
            {
                return Values.TryGetValue(name, out var value) ? value : null!;
            }

            public void WriteString(string name, string value)
            {
                Values[name] = value;
            }

            public void WriteDword(string name, int value)
            {
                Values[name] = value;
            }

            public void WriteMultiString(string name, string[] value)
            {
                Values[name] = value;
            }

            public void DeleteValues(IEnumerable<string> names)
            {
                foreach (var name in names)
                {
                    Values.Remove(name);
                }
            }
        }

        #endregion The stored values
    }
}
