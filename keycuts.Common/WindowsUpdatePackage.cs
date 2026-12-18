using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace keycuts.Common
{
    /// <summary>
    /// Windows (#369): the release's MSI for this process's architecture, installed silently. The MSI is per-user, so it needs no
    /// elevation and shows nothing with <c>/qn</c>. A hidden PowerShell helper waits for keycuts to quit (so no file is in use),
    /// runs <c>msiexec</c>, writes its exit code, and starts keycuts again: the MSI's own restart handling isn't relied on, since
    /// it shows no dialog with <c>/qn</c> and doesn't promise a relaunch. Only the copy the MSI installed updates itself.
    /// </summary>
    public class WindowsUpdatePackage : IUpdatePackage
    {
        public const string NotInstalledReason = "Only the installed keycuts updates itself.";

        public const string ScriptFileName = "install-update.ps1";

        /// <summary>The helper. Its exit code file is what <see cref="AutoUpdater.ReadLastRun"/> reads; "busy" means keycuts never quit.</summary>
        public const string Script = """
            param([int]$WaitFor, [string]$Msi, [string]$Log, [string]$Result, [string]$Exe, [string]$Relaunch)
            # keycuts' automatic update (#369): wait for keycuts to quit, install the MSI silently, then start keycuts again
            $deadline = (Get-Date).AddSeconds(60)
            while ((Get-Process -Id $WaitFor -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
            if (Get-Process -Id $WaitFor -ErrorAction SilentlyContinue) {
                Set-Content -LiteralPath $Result -Value 'busy' -Encoding ascii
                exit 1
            }
            $code = 'start'
            try {
                $arguments = '/i "{0}" /qn /norestart /l*v "{1}"' -f $Msi, $Log
                $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
                $code = $process.ExitCode
            } catch { }
            Set-Content -LiteralPath $Result -Value $code -Encoding ascii
            if ($Relaunch -eq 'background') { Start-Process -FilePath $Exe -ArgumentList '--background' }
            elseif ($Relaunch -eq 'window') { Start-Process -FilePath $Exe }
            """;

        private static readonly byte[] MsiSignature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        private readonly string runningFolder;

        private readonly Func<string> installFolder;

        private readonly Architecture architecture;

        /// <param name="runningFolder">This copy's folder; null is <see cref="AppContext.BaseDirectory"/>.</param>
        /// <param name="installFolder">Where the MSI installed keycuts (HKCU <c>InstallFolder</c>); null reads it. Tests pass their own.</param>
        /// <param name="architecture">The MSI to fetch; null is this process's.</param>
        public WindowsUpdatePackage(string runningFolder = null, Func<string> installFolder = null, Architecture? architecture = null)
        {
            this.runningFolder = runningFolder ?? AppContext.BaseDirectory;
            this.installFolder = installFolder ?? (() => RegistryStuff.GetString("InstallFolder"));
            this.architecture = architecture ?? RuntimeInformation.ProcessArchitecture;
        }

        public string WhyNot
        {
            get
            {
                var installed = installFolder();
                return !string.IsNullOrWhiteSpace(installed) && NameConflicts.IsSameFolder(installed, runningFolder) ? null : NotInstalledReason;
            }
        }

        public string AssetName
        {
            get { return "keycuts-setup-" + (architecture == Architecture.Arm64 ? "arm64" : "x64") + ".msi"; }
        }

        /// <summary>The checksum matched; this only makes sure it is an MSI (a compound file) at all.</summary>
        public string Prepare(string download, Version version, string folder)
        {
            var header = new byte[MsiSignature.Length];
            using (var stream = File.OpenRead(download))
            {
                if (stream.Read(header, 0, header.Length) != header.Length || !header.AsSpan().SequenceEqual(MsiSignature))
                {
                    throw new UpdateRejectedException("the download isn\u2019t an installer");
                }
            }

            return download;
        }

        public void StartInstall(string prepared, Version version, int processId, UpdateRelaunch relaunch, string resultFile)
        {
            var folder = Path.GetDirectoryName(resultFile);
            var script = Path.Combine(folder, ScriptFileName);
            File.WriteAllText(script, Script.Replace("\n", "\r\n"), new UTF8Encoding(true));

            var info = new ProcessStartInfo(PowerShellPath())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = folder
            };
            foreach (var argument in new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script,
                "-WaitFor", processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-Msi", prepared,
                "-Log", Path.Combine(folder, "install.log"),
                "-Result", resultFile,
                "-Exe", Path.Combine(runningFolder, "keycuts.GUI.exe"),
                "-Relaunch", RelaunchName(relaunch)
            })
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info) ?? throw new InvalidOperationException("PowerShell didn't start.");
        }

        public static string RelaunchName(UpdateRelaunch relaunch)
        {
            return relaunch switch
            {
                UpdateRelaunch.Background => "background",
                UpdateRelaunch.Window => "window",
                _ => "none"
            };
        }

        private static string PowerShellPath()
        {
            var system = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            return Path.Combine(system, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        }
    }
}
