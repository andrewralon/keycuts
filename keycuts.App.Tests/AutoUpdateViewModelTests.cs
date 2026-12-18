using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using keycuts.Common;
using keycuts.GUI;
using keycuts.GUI.ViewModels;
using Xunit;

namespace keycuts.Tests
{
    /// <summary>
    /// Install updates automatically (#369, #370) in the footer and Settings: the toggle, and the lines for ready, installed and
    /// failed. The updater runs on fakes: no network, settings or installs. The running version is 1.1.1; the release 1.2.0.
    /// </summary>
    public class AutoUpdateViewModelTests : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "keycuts-tests-" + Guid.NewGuid().ToString("N"));

        private readonly FakeReleaseSource source = new();

        private readonly FakeUpdateState state = new();

        private readonly FakeDownloader downloader = new();

        private readonly FakePackage package = new();

        private readonly List<UpdateRelaunch> installs = new();

        private readonly List<string> opened = new();

        public void Dispose()
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }

        private (UpdateNoticeViewModel Notice, AutoUpdater Updater) NewNotice(string current = "1.1.1.0")
        {
            var release = UpdateFakes.ReleaseWithInstaller(downloader);
            source.Next = () => release;
            state.LatestReleaseSeen = ("1.2.0", release.Url);
            var checker = UpdateFakes.Checker(source, state, current);
            var updater = new AutoUpdater(checker, source, state, downloader, package, folder, processId: 7);
            var notice = new UpdateNoticeViewModel(checker, opened.Add, updater, relaunch =>
            {
                installs.Add(relaunch);
                return true;
            });
            return (notice, updater);
        }

        private sealed class Store : ISettingsStore
        {
            public Settings Stored { get; set; } = new Settings { OutputFolder = @"C:\Shortcuts" };

            public List<Settings> Saves { get; } = new();

            public Settings Load() => Stored;

            public string? SaveOptions(Settings settings)
            {
                Saves.Add(settings);
                return null;
            }

            public FolderSaveResult SaveOutputFolder(string folder) => new FolderSaveResult(true, null);
        }

        private SettingsViewModel NewSettings(UpdateNoticeViewModel notice, Store? store = null)
        {
            return new SettingsViewModel(store ?? new Store(), checkFolder: _ => null, directoryExists: _ => true,
                updates: notice.Checker, openUrl: opened.Add)
            {
                AutoUpdate = notice.AutoUpdate,
                InstallUpdate = notice.Install
            };
        }

        #region The footer

        [Fact]
        public async Task Footer_OnceReady_OffersInstallNow_WhichInstallsAndCantBeDismissed()
        {
            var (notice, updater) = NewNotice();

            notice.Refresh();
            await WaitFor(() => updater.State == AutoUpdateState.Ready);

            Assert.True(notice.IsVisible);
            Assert.Equal("keycuts 1.2.0 is ready", notice.Message);
            Assert.Equal("install now", notice.LinkText);
            Assert.Equal("install now keycuts 1.2.0", notice.DownloadName);
            Assert.False(notice.CanDismiss);

            notice.DownloadCommand.Execute(null);
            Assert.Equal(new[] { UpdateRelaunch.Window }, installs);
        }

        [Fact]
        public async Task Footer_WhileDownloading_SaysNothing()
        {
            var (notice, updater) = NewNotice();
            downloader.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            notice.Refresh();
            await WaitFor(() => updater.State == AutoUpdateState.Downloading);

            Assert.False(notice.IsVisible);
            Assert.Equal(string.Empty, notice.Message);
            downloader.Hold.SetResult(true);
            await WaitFor(() => updater.State == AutoUpdateState.Ready);
        }

        [Fact]
        public void Footer_SettingOff_ShowsTheNoticeOnly()
        {
            var (notice, updater) = NewNotice();
            state.Install = false;

            notice.Refresh();

            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.Equal("keycuts 1.2.0 is available", notice.Message);
            Assert.Equal("download", notice.LinkText);
            Assert.True(notice.CanDismiss);
            Assert.Empty(downloader.Requested);
        }

        [Fact]
        public async Task Footer_TurningTheSettingOff_DropsAReadyInstall_AndShowsTheNotice()
        {
            var (notice, updater) = NewNotice();
            notice.Refresh();
            await WaitFor(() => updater.State == AutoUpdateState.Ready);

            state.Install = false;
            notice.Refresh();

            Assert.Equal(AutoUpdateState.Idle, updater.State);
            Assert.Equal("keycuts 1.2.0 is available", notice.Message);
        }

        [Fact]
        public void Footer_AfterAnInstall_SaysUpdated_WithWhatsNew_AndCanBeClosed()
        {
            state.PendingUpdate = ("1.2.0", 1);
            var (notice, updater) = NewNotice("1.2.0.0");
            updater.ReadLastRun();
            notice.Refresh();

            Assert.Equal("Updated to 1.2.0", notice.Message);
            Assert.Equal("what\u2019s new", notice.LinkText);
            notice.DownloadCommand.Execute(null);
            Assert.Equal(new[] { "https://github.com/andrewralon/keycuts/releases/tag/v1.2.0" }, opened);

            notice.DismissCommand.Execute(null);
            Assert.False(notice.IsVisible);
            // Closing it dismisses nothing for later releases
            Assert.True(string.IsNullOrEmpty(state.DismissedRelease));
        }

        [Fact]
        public async Task Footer_AFailure_SaysSo_WithDownload()
        {
            var (notice, updater) = NewNotice();
            downloader.Files[UpdateFakes.MsiUrl] = new byte[] { 1, 2, 3 };

            notice.Refresh();
            await WaitFor(() => updater.State == AutoUpdateState.Failed);

            Assert.Equal("Couldn\u2019t install keycuts 1.2.0", notice.Message);
            Assert.Equal("download", notice.LinkText);
            Assert.True(notice.CanDismiss);
        }

        #endregion The footer

        #region Settings

        [Fact]
        public void Settings_LoadsTheToggle_StoresItAtOnce_AndRestoreDefaultsTurnsItOn()
        {
            var (notice, _) = NewNotice();
            var store = new Store { Stored = new Settings { OutputFolder = @"C:\Shortcuts", InstallUpdates = false } };
            var vm = NewSettings(notice, store);
            Assert.False(vm.InstallUpdates);

            vm.InstallUpdates = true;
            Assert.True(Assert.Single(store.Saves).InstallUpdates);

            vm.InstallUpdates = false;
            vm.RestoreDefaultsCommand.Execute(null);
            Assert.True(vm.InstallUpdates);
            Assert.True(store.Saves[^1].InstallUpdates);
        }

        [Fact]
        public void Settings_TheToggleIsOnByDefault_AndNeedsTheDailyCheck()
        {
            Assert.True(new Settings().InstallUpdates);
            Assert.True(Settings.Defaults().InstallUpdates);

            var (notice, _) = NewNotice();
            var vm = NewSettings(notice);
            vm.CheckForUpdates = false;
            Assert.False(vm.IsInstallUpdatesEnabled);
            vm.CheckForUpdates = true;
            Assert.True(vm.IsInstallUpdatesEnabled);
        }

        [Fact]
        public async Task Settings_VersionLine_FollowsTheUpdate_ReadyThenInstallNow()
        {
            var (notice, updater) = NewNotice();
            notice.Refresh();
            await WaitFor(() => updater.State == AutoUpdateState.Ready);
            var vm = NewSettings(notice);

            Assert.Equal("keycuts 1.2.0 installs when you close this window.", vm.UpdateStatusText);
            Assert.Equal("install now", vm.UpdateLinkText);
            Assert.True(vm.IsUpdateAvailable);

            vm.DownloadUpdateCommand.Execute(null);
            Assert.Equal(new[] { UpdateRelaunch.Window }, installs);
        }

        [Fact]
        public async Task Settings_VersionLine_SaysWhyItFailed_AsAnError()
        {
            var (notice, updater) = NewNotice();
            downloader.Files[UpdateFakes.MsiUrl] = new byte[] { 1, 2, 3 };
            notice.Refresh();
            await WaitFor(() => updater.State == AutoUpdateState.Failed);
            var vm = NewSettings(notice);

            Assert.Equal("Couldn\u2019t install 1.2.0: the download didn\u2019t match its checksum.", vm.UpdateStatusText);
            Assert.True(vm.HasUpdateProblem);
            Assert.Equal("download", vm.UpdateLinkText);
        }

        [Fact]
        public void Settings_VersionLine_SaysWhyACopyCantInstall()
        {
            var (notice, _) = NewNotice();
            package.WhyNot = "Only the installed keycuts updates itself.";
            notice.Refresh();
            var vm = NewSettings(notice);

            Assert.Equal("keycuts 1.2.0 is available. Only the installed keycuts updates itself.", vm.UpdateStatusText);
            Assert.Equal("download", vm.UpdateLinkText);
        }

        [Fact]
        public void Settings_VersionLine_AfterAnInstall_SaysUpdated()
        {
            state.PendingUpdate = ("1.2.0", 1);
            var (notice, updater) = NewNotice("1.2.0.0");
            updater.ReadLastRun();
            var vm = NewSettings(notice);

            Assert.Equal("Updated to 1.2.0.", vm.UpdateStatusText);
            Assert.False(vm.IsUpdateAvailable);
        }

        #endregion Settings

        /// <summary>The updater's work runs on the thread pool here (no UI thread): wait for it, briefly.</summary>
        private static async Task WaitFor(Func<bool> condition)
        {
            for (var i = 0; i < 200 && !condition(); i++)
            {
                await Task.Delay(10);
            }

            Assert.True(condition());
        }
    }
}
