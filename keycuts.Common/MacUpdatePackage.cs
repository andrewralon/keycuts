using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace keycuts.Common
{
    /// <summary>
    /// macOS (#370): the release's <c>keycuts-mac-&lt;arch&gt;.zip</c>, the same notarized <c>keycuts.app</c> the <c>.pkg</c> holds,
    /// swapped for the running bundle. A <c>.pkg</c> always asks for an admin password; this doesn't, as long as this user can
    /// replace the bundle (the <c>.pkg</c> hands <c>keycuts.app</c> to the user who installed it). Before anything is replaced the
    /// unpacked app must pass <c>codesign --verify --deep --strict</c>, be signed by the same Developer ID team as the running app,
    /// and carry the release's version. The swap is done by a <c>/bin/sh</c> helper this app starts, so macOS counts it as this
    /// app's (App Management lets an app replace a bundle of its own team): it waits for keycuts to quit, moves the old bundle
    /// aside, moves the new one in (putting the old one back if that fails), writes its result, and opens keycuts again.
    /// </summary>
    public class MacUpdatePackage : IUpdatePackage
    {
        public const string NotInApplicationsReason = "Only keycuts in Applications updates itself.";

        public const string NotSignedReason = "Only a signed keycuts updates itself.";

        public const string ScriptFileName = "install-update.sh";

        /// <summary>The helper: $1 the process, $2 the new app, $3 the bundle to replace, $4 the result file, $5 none, background or window.</summary>
        public const string Script = """
            #!/bin/sh
            # keycuts' automatic update (#370): wait for keycuts to quit, swap the app bundle, then open keycuts again
            pid=$1 new=$2 app=$3 result=$4 relaunch=$5
            i=0
            while kill -0 "$pid" 2>/dev/null; do
              i=$((i + 1))
              if [ "$i" -gt 300 ]; then echo busy > "$result"; exit 1; fi
              sleep 0.2
            done
            old="${new%/*}/previous.app"
            rm -rf "$old"
            if mv "$app" "$old"; then
              if mv "$new" "$app"; then
                echo 0 > "$result"
                rm -rf "$old"
              else
                mv "$old" "$app"
                echo move-in > "$result"
              fi
            else
              echo move-out > "$result"
            fi
            case "$relaunch" in
              background) /usr/bin/open -g "$app" --args --background ;;
              window) /usr/bin/open "$app" ;;
            esac
            """;

        private const int W_OK = 2;

        private readonly string bundle;

        private readonly Architecture architecture;

        private readonly Func<string, string[], (int ExitCode, string Output)> run;

        private readonly Func<string, bool> isWritable;

        /// <param name="bundle">The running <c>keycuts.app</c>; null finds it from <see cref="AppContext.BaseDirectory"/> (<c>Contents/MacOS</c>).</param>
        /// <param name="run">Runs a tool and returns its exit code and output (stdout and stderr); tests pass a fake.</param>
        /// <param name="isWritable">Whether this user may change a folder; tests pass a fake.</param>
        public MacUpdatePackage(string bundle = null, Architecture? architecture = null, Func<string, string[], (int, string)> run = null,
            Func<string, bool> isWritable = null)
        {
            this.bundle = bundle ?? FindBundle(AppContext.BaseDirectory);
            this.architecture = architecture ?? RuntimeInformation.ProcessArchitecture;
            this.run = run ?? Run;
            this.isWritable = isWritable ?? IsWritable;
        }

        public string AssetName
        {
            get { return "keycuts-mac-" + (architecture == Architecture.Arm64 ? "arm64" : "x64") + ".zip"; }
        }

        /// <summary>
        /// Null when the bundle is <c>keycuts.app</c> in an Applications folder (a dev or test bundle elsewhere never replaces
        /// itself) and this user can move it out of that folder and replace it.
        /// </summary>
        public string WhyNot
        {
            get
            {
                if (bundle == null || !string.Equals(Path.GetFileName(bundle), "keycuts.app", StringComparison.Ordinal) ||
                    !string.Equals(Path.GetFileName(Path.GetDirectoryName(bundle)), "Applications", StringComparison.Ordinal))
                {
                    return NotInApplicationsReason;
                }

                var parent = Path.GetDirectoryName(bundle);
                return isWritable(parent) && isWritable(bundle) ? null : $"keycuts can\u2019t replace itself in {parent}.";
            }
        }

        public string Prepare(string download, Version version, string folder)
        {
            var unpacked = Path.Combine(folder, "unpacked");
            if (Directory.Exists(unpacked))
            {
                Directory.Delete(unpacked, true);
            }

            Directory.CreateDirectory(unpacked);
            if (run("/usr/bin/ditto", new[] { "-x", "-k", download, unpacked }).ExitCode != 0)
            {
                throw new UpdateRejectedException("the download couldn\u2019t be unpacked");
            }

            var app = Path.Combine(unpacked, "keycuts.app");
            if (!Directory.Exists(app))
            {
                throw new UpdateRejectedException("the download has no keycuts.app");
            }

            if (run("/usr/bin/codesign", new[] { "--verify", "--deep", "--strict", app }).ExitCode != 0)
            {
                throw new UpdateRejectedException("its signature isn\u2019t valid");
            }

            var team = TeamOf(app);
            var ours = TeamOf(bundle);
            if (ours == null)
            {
                throw new UpdateRejectedException(NotSignedReason);
            }

            if (team != ours)
            {
                throw new UpdateRejectedException("it isn\u2019t signed by keycuts\u2019 developer");
            }

            var plist = Path.Combine(app, "Contents", "Info.plist");
            var (exit, shown) = run("/usr/bin/plutil", new[] { "-extract", "CFBundleShortVersionString", "raw", "-o", "-", plist });
            if (exit != 0 || !UpdateChecker.TryParseVersion(shown, out var inside) || !inside.Equals(UpdateChecker.Normalize(version)))
            {
                throw new UpdateRejectedException("it isn\u2019t version " + version.ToString(3));
            }

            return app;
        }

        public void StartInstall(string prepared, Version version, int processId, UpdateRelaunch relaunch, string resultFile)
        {
            var folder = Path.GetDirectoryName(resultFile);
            var script = Path.Combine(folder, ScriptFileName);
            File.WriteAllText(script, Script.Replace("\r\n", "\n"), new UTF8Encoding(false));

            var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = folder };
            foreach (var argument in new[]
            {
                script, processId.ToString(System.Globalization.CultureInfo.InvariantCulture), prepared, bundle, resultFile,
                WindowsUpdatePackage.RelaunchName(relaunch)
            })
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info) ?? throw new InvalidOperationException("The helper didn't start.");
        }

        /// <summary>The Developer ID team that signed <paramref name="app"/>, or null for none (ad-hoc, unsigned, unreadable).</summary>
        public string TeamOf(string app)
        {
            var (exit, output) = run("/usr/bin/codesign", new[] { "-dv", "--verbose=2", app });
            return exit == 0 ? ParseTeam(output) : null;
        }

        /// <summary>The <c>TeamIdentifier=</c> line of <c>codesign -dv</c>; null when it's missing or "not set".</summary>
        public static string ParseTeam(string codesignOutput)
        {
            foreach (var raw in (codesignOutput ?? string.Empty).Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("TeamIdentifier=", StringComparison.Ordinal))
                {
                    var team = line.Substring("TeamIdentifier=".Length).Trim();
                    return team.Length == 0 || team == "not set" ? null : team;
                }
            }

            return null;
        }

        /// <summary>The <c>.app</c> two folders above <c>Contents/MacOS</c>, or null for a copy that isn't in a bundle.</summary>
        public static string FindBundle(string executableFolder)
        {
            var macos = Path.TrimEndingDirectorySeparator(executableFolder ?? string.Empty);
            var contents = Path.GetDirectoryName(macos);
            var app = contents == null ? null : Path.GetDirectoryName(contents);
            return Path.GetFileName(macos) == "MacOS" && Path.GetFileName(contents) == "Contents" &&
                app != null && app.EndsWith(".app", StringComparison.Ordinal) ? app : null;
        }

        private static (int, string) Run(string tool, string[] arguments)
        {
            var info = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info) ?? throw new IOException(tool + " didn't start.");
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(120_000))
            {
                process.Kill();
                throw new IOException(tool + " didn't finish.");
            }

            return (process.ExitCode, output + error.Result);
        }

        private static bool IsWritable(string path)
        {
            return OperatingSystem.IsMacOS() && access(path, W_OK) == 0;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int access(string path, int mode);
    }
}
