#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using keycuts.Common;
using Xunit;

namespace keycuts.Tests
{
    /// <summary>
    /// What each system installs (#369, #370), and the release's files as GitHub lists them. No network, no installs: tools are
    /// fakes, and the macOS helper runs only on folders in a temp folder.
    /// </summary>
    public class UpdatePackageTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "keycuts-tests-" + Guid.NewGuid().ToString("N"));

        public UpdatePackageTests()
        {
            Directory.CreateDirectory(root);
        }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }

        #region The release's files

        [Fact]
        public void Parse_ReadsTheAssetsAndNotes_KeepingOnlyThisRepositorysFiles()
        {
            var release = GitHubReleaseSource.Parse("""
                {
                  "tag_name": "v1.2.0",
                  "html_url": "https://github.com/andrewralon/keycuts/releases/tag/v1.2.0",
                  "body": "Fixes.\n<!-- keycuts:no-auto-update -->",
                  "assets": [
                    { "name": "keycuts-setup-x64.msi", "browser_download_url": "https://github.com/andrewralon/keycuts/releases/download/v1.2.0/keycuts-setup-x64.msi" },
                    { "name": "evil.msi", "browser_download_url": "https://example.com/andrewralon/keycuts/evil.msi" },
                    { "name": "plain.msi", "browser_download_url": "http://github.com/andrewralon/keycuts/releases/download/v1.2.0/plain.msi" },
                    { "name": "", "browser_download_url": "https://github.com/andrewralon/keycuts/releases/download/v1.2.0/x" },
                    "not an object",
                    { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/andrewralon/keycuts/releases/download/v1.2.0/SHA256SUMS.txt" }
                  ]
                }
                """);

            Assert.Equal(new[] { "keycuts-setup-x64.msi", "SHA256SUMS.txt" }, release.Assets.Select(a => a.Name));
            Assert.NotNull(release.FindAsset("SHA256SUMS.txt"));
            Assert.Null(release.FindAsset("evil.msi"));
            Assert.Contains(AutoUpdater.NoAutoUpdateMarker, release.Notes);
        }

        [Fact]
        public void Parse_WithoutAssetsOrNotes_HasNone()
        {
            var release = GitHubReleaseSource.Parse("{\"tag_name\":\"v1.2.0\"}");

            Assert.Empty(release.Assets);
            Assert.Equal(string.Empty, release.Notes);
        }

        #endregion The release's files

        #region Windows

        [Theory]
        [InlineData(Architecture.X64, "keycuts-setup-x64.msi")]
        [InlineData(Architecture.Arm64, "keycuts-setup-arm64.msi")]
        public void Windows_FetchesTheMsiForThisProcess(Architecture architecture, string expected)
        {
            Assert.Equal(expected, new WindowsUpdatePackage(@"C:\x\", () => @"C:\x\", architecture).AssetName);
        }

        [WindowsTheory]
        [InlineData(@"C:\Users\me\AppData\Local\Programs\keycuts\", @"C:\Users\me\AppData\Local\Programs\keycuts\", true)]
        [InlineData(@"C:\Users\me\AppData\Local\Programs\keycuts\", @"C:\Users\me\AppData\Local\Programs\keycuts", true)]
        [InlineData(@"C:\Users\me\Downloads\keycuts-portable\", @"C:\Users\me\AppData\Local\Programs\keycuts\", false)]
        [InlineData(@"C:\Users\me\Downloads\keycuts-portable\", null, false)]
        public void Windows_OnlyTheInstalledCopyUpdatesItself(string running, string? installed, bool can)
        {
            var package = new WindowsUpdatePackage(running, () => installed!, Architecture.X64);

            Assert.Equal(can ? null : WindowsUpdatePackage.NotInstalledReason, package.WhyNot);
        }

        [Fact]
        public void Windows_Prepare_TakesAnMsi_AndRejectsAnythingElse()
        {
            var package = new WindowsUpdatePackage(root, () => root, Architecture.X64);
            var msi = Path.Combine(root, "a.msi");
            File.WriteAllBytes(msi, new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0 });
            var html = Path.Combine(root, "b.msi");
            File.WriteAllText(html, "<html>not found</html>");

            Assert.Equal(msi, package.Prepare(msi, new Version(1, 2, 0), root));
            Assert.Throws<UpdateRejectedException>(() => package.Prepare(html, new Version(1, 2, 0), root));
        }

        [Fact]
        public void Windows_TheHelper_WaitsInstallsSilentlyWritesItsCodeAndRelaunches()
        {
            var script = WindowsUpdatePackage.Script;

            Assert.Contains("Get-Process -Id $WaitFor", script);
            Assert.Contains("/qn /norestart", script);
            Assert.Contains("Set-Content -LiteralPath $Result", script);
            Assert.Contains("'--background'", script);
            Assert.Equal(AutoUpdater.BackgroundArgument, "--background");
        }

        #endregion Windows

        #region macOS

        [MacTheory]
        [InlineData("/Applications/keycuts.app/Contents/MacOS/", "/Applications/keycuts.app")]
        [InlineData("/Applications/keycuts.app/Contents/MacOS", "/Applications/keycuts.app")]
        [InlineData("/Users/me/repo/keycuts.App/bin/Debug/net10.0/", null)]
        public void Mac_FindBundle_IsTheAppAroundContentsMacOS(string executableFolder, string? expected)
        {
            Assert.Equal(expected, MacUpdatePackage.FindBundle(executableFolder));
        }

        [MacTheory]
        [InlineData("/Applications/keycuts.app", true, null)]
        [InlineData("/Users/me/Applications/keycuts.app", true, null)]
        [InlineData("/Applications/keycuts.app", false, "keycuts can\u2019t replace itself in /Applications.")]
        [InlineData("/Users/me/Desktop/keycuts.app", true, MacUpdatePackage.NotInApplicationsReason)]
        [InlineData("/Applications/keycuts copy.app", true, MacUpdatePackage.NotInApplicationsReason)]
        [InlineData(null, true, MacUpdatePackage.NotInApplicationsReason)]
        public void Mac_OnlyAWritableAppInApplications_UpdatesItself(string? bundle, bool writable, string? expected)
        {
            var package = new MacUpdatePackage(bundle!, Architecture.Arm64, (tool, args) => (0, ""), _ => writable);

            Assert.Equal(expected, package.WhyNot);
            Assert.Equal("keycuts-mac-arm64.zip", package.AssetName);
        }

        [Theory]
        [InlineData("Executable=/x\nTeamIdentifier=ABCDE12345\nSealed Resources version=2", "ABCDE12345")]
        [InlineData("TeamIdentifier=not set", null)]
        [InlineData("Signature=adhoc", null)]
        [InlineData("", null)]
        public void Mac_ParseTeam_ReadsCodesign(string output, string? expected)
        {
            Assert.Equal(expected, MacUpdatePackage.ParseTeam(output));
        }

        private (MacUpdatePackage Package, List<string> Calls) FakeMac(string newTeam = "TEAM1", string ourTeam = "TEAM1", string shownVersion = "1.2.0",
            bool validSignature = true)
        {
            var bundle = Path.Combine(root, "Applications", "keycuts.app");
            var calls = new List<string>();
            var package = new MacUpdatePackage(bundle, Architecture.Arm64, (tool, args) =>
            {
                calls.Add(Path.GetFileName(tool) + " " + string.Join(" ", args.Take(2)));
                switch (Path.GetFileName(tool))
                {
                    case "ditto":
                        Directory.CreateDirectory(Path.Combine(args[3], "keycuts.app", "Contents"));
                        return (0, "");
                    case "codesign" when args[0] == "--verify":
                        return (validSignature ? 0 : 1, "");
                    case "codesign":
                        return (0, "TeamIdentifier=" + (args[2] == bundle ? ourTeam : newTeam));
                    case "plutil":
                        return (0, shownVersion + "\n");
                    default:
                        return (1, "");
                }
            }, _ => true);
            return (package, calls);
        }

        [Fact]
        public void Mac_Prepare_UnpacksAndChecksTheSignatureTeamAndVersion()
        {
            var (package, calls) = FakeMac();

            var app = package.Prepare(Path.Combine(root, "keycuts-mac-arm64.zip"), new Version(1, 2, 0), root);

            Assert.Equal(Path.Combine(root, "unpacked", "keycuts.app"), app);
            Assert.Equal(new[] { "ditto -x -k", "codesign --verify --deep", "codesign -dv --verbose=2", "codesign -dv --verbose=2", "plutil -extract CFBundleShortVersionString" }, calls);
        }

        [Fact]
        public void Mac_Prepare_RejectsABadSignature_AnotherTeam_AnUnsignedRunningApp_AndAnotherVersion()
        {
            var download = Path.Combine(root, "keycuts-mac-arm64.zip");
            var version = new Version(1, 2, 0);

            Assert.Throws<UpdateRejectedException>(() => FakeMac(validSignature: false).Package.Prepare(download, version, root));
            Assert.Throws<UpdateRejectedException>(() => FakeMac(newTeam: "OTHER").Package.Prepare(download, version, root));
            Assert.Equal(MacUpdatePackage.NotSignedReason,
                Assert.Throws<UpdateRejectedException>(() => FakeMac(ourTeam: "not set").Package.Prepare(download, version, root)).Message);
            Assert.Throws<UpdateRejectedException>(() => FakeMac(shownVersion: "1.1.9").Package.Prepare(download, version, root));
        }

        /// <summary>The real helper on throwaway bundles: it waits for the process, swaps the bundle, and says 0.</summary>
        [MacFact]
        public void Mac_TheHelper_SwapsTheBundleOnceTheAppQuits()
        {
            var (app, fresh, result) = Bundles();
            using var running = Process.Start("/bin/sleep", "1")!;

            var helper = RunHelper(running.Id, fresh, app, result);

            Assert.True(running.HasExited, "the helper must wait for the app to quit");
            Assert.Equal(0, helper);
            Assert.Equal("0", File.ReadAllText(result).Trim());
            Assert.Equal("new", File.ReadAllText(Path.Combine(app, "Contents", "version")));
            Assert.False(Directory.Exists(fresh));
            Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(fresh)!, "previous.app")));
        }

        /// <summary>When the new bundle can't be moved in, the old one goes back where it was.</summary>
        [MacFact]
        public void Mac_TheHelper_PutsTheOldBundleBack_WhenTheNewOneCantMoveIn()
        {
            var (app, fresh, result) = Bundles();
            Directory.Delete(fresh, true);

            Assert.Equal(0, RunHelper(999999, fresh, app, result));

            Assert.Equal("move-in", File.ReadAllText(result).Trim());
            Assert.Equal("old", File.ReadAllText(Path.Combine(app, "Contents", "version")));
        }

        private (string App, string Fresh, string Result) Bundles()
        {
            var app = Path.Combine(root, "Applications", "keycuts.app");
            var staging = Path.Combine(root, "updates", "1.2.0");
            var fresh = Path.Combine(staging, "unpacked", "keycuts.app");
            Directory.CreateDirectory(Path.Combine(app, "Contents"));
            Directory.CreateDirectory(Path.Combine(fresh, "Contents"));
            File.WriteAllText(Path.Combine(app, "Contents", "version"), "old");
            File.WriteAllText(Path.Combine(fresh, "Contents", "version"), "new");
            return (app, fresh, Path.Combine(staging, "result"));
        }

        private int RunHelper(int pid, string fresh, string app, string result)
        {
            var script = Path.Combine(root, MacUpdatePackage.ScriptFileName);
            File.WriteAllText(script, MacUpdatePackage.Script);
            var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            foreach (var argument in new[] { script, pid.ToString(), fresh, app, result, "none" })
            {
                info.ArgumentList.Add(argument);
            }

            using var helper = Process.Start(info)!;
            Assert.True(helper.WaitForExit(30_000));
            return helper.ExitCode;
        }

        #endregion macOS
    }
}
