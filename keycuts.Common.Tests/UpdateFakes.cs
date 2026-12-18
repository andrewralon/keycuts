#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using keycuts.Common;

namespace keycuts.Tests
{
    /// <summary>A release source that never touches the network (#171).</summary>
    sealed class FakeReleaseSource : IReleaseSource
    {
        public Func<LatestRelease> Next { get; set; } = () => Release("v1.1.1");

        /// <summary>When set, answers instead of <see cref="Next"/>, so a test can hold a request open.</summary>
        public Func<Task<LatestRelease>>? NextAsync { get; set; }

        public int Calls { get; private set; }

        /// <summary>The most requests that were open at once.</summary>
        public int MaxConcurrent { get; private set; }

        private int open;

        public static LatestRelease Release(string tag, string? url = null)
        {
            return new LatestRelease(tag, url ?? "https://github.com/andrewralon/keycuts/releases/tag/" + tag);
        }

        public async Task<LatestRelease> GetLatestAsync(CancellationToken cancellationToken)
        {
            Calls++;
            MaxConcurrent = Math.Max(MaxConcurrent, Interlocked.Increment(ref open));
            try
            {
                return NextAsync != null ? await NextAsync() : Next();
            }
            finally
            {
                Interlocked.Decrement(ref open);
            }
        }
    }

    /// <summary>The update check's state without the registry.</summary>
    sealed class FakeUpdateState : IUpdateStateStore
    {
        private DateTimeOffset? lastCheck;

        private (string Version, string Url)? latestReleaseSeen;

        private string? dismissedRelease;

        public bool Enabled { get; set; } = true;

        /// <summary>Thrown by every read, as an unreadable registry key would.</summary>
        public Exception? ReadFailure { get; set; }

        /// <summary>Thrown by every write.</summary>
        public Exception? WriteFailure { get; set; }

        public int Writes { get; private set; }

        public bool CheckForUpdates
        {
            get { return Read(Enabled); }
        }

        public DateTimeOffset? LastCheck
        {
            get { return Read(lastCheck); }
            set { Write(); lastCheck = value; }
        }

        // One property for the pair, as in the real store, so a test can't set a version without its URL
        public (string Version, string Url)? LatestReleaseSeen
        {
            get { return Read(latestReleaseSeen); }
            set { Write(); latestReleaseSeen = value; }
        }

        public string DismissedRelease
        {
            get { return Read(dismissedRelease)!; }
            set { Write(); dismissedRelease = value; }
        }

        private (string Version, int Attempts)? pendingUpdate;

        private string? failedUpdate;

        /// <summary>Install updates automatically (#369); on, as for a new install.</summary>
        public bool Install { get; set; } = true;

        public bool InstallUpdates
        {
            get { return Read(Install); }
        }

        public (string Version, int Attempts)? PendingUpdate
        {
            get { return Read(pendingUpdate); }
            set { Write(); pendingUpdate = value; }
        }

        public string FailedUpdate
        {
            get { return Read(failedUpdate)!; }
            set { Write(); failedUpdate = value; }
        }

        private T Read<T>(T value)
        {
            if (ReadFailure != null)
            {
                throw ReadFailure;
            }

            return value;
        }

        private void Write()
        {
            if (WriteFailure != null)
            {
                throw WriteFailure;
            }

            Writes++;
        }
    }

    /// <summary>Downloads without the network (#369): each URL answers with the bytes given, or throws.</summary>
    sealed class FakeDownloader : IUpdateDownloader
    {
        public Dictionary<string, byte[]> Files { get; } = new Dictionary<string, byte[]>();

        public Exception? Failure { get; set; }

        public List<string> Requested { get; } = new List<string>();

        /// <summary>When set, the checksum list waits for it, so a test sees the download in progress.</summary>
        public TaskCompletionSource<bool>? Hold { get; set; }

        public async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
        {
            Requested.Add(url);
            if (Hold != null)
            {
                await Hold.Task;
            }

            if (Failure != null)
            {
                throw Failure;
            }

            return System.Text.Encoding.UTF8.GetString(Get(url));
        }

        public Task DownloadAsync(string url, string file, CancellationToken cancellationToken)
        {
            Requested.Add(url);
            if (Failure != null)
            {
                throw Failure;
            }

            File.WriteAllBytes(file, Get(url));
            return Task.CompletedTask;
        }

        private byte[] Get(string url)
        {
            return Files.TryGetValue(url, out var bytes) ? bytes : throw new System.Net.Http.HttpRequestException("404 " + url);
        }
    }

    /// <summary>An installer that installs nothing (#369): it records what it was asked, in order, into <see cref="Log"/>.</summary>
    sealed class FakePackage : IUpdatePackage
    {
        public string? WhyNot { get; set; }

        public string AssetName { get; set; } = "keycuts-setup-x64.msi";

        /// <summary>Thrown by Prepare, as a bad signature would be.</summary>
        public string? Reject { get; set; }

        public Exception? StartFailure { get; set; }

        public List<string> Log { get; } = new List<string>();

        public (string Prepared, Version Version, int ProcessId, UpdateRelaunch Relaunch, string ResultFile)? Started { get; private set; }

        public string Prepare(string download, Version version, string folder)
        {
            Log.Add("prepare " + Path.GetFileName(download));
            if (Reject != null)
            {
                throw new UpdateRejectedException(Reject);
            }

            return download;
        }

        public void StartInstall(string prepared, Version version, int processId, UpdateRelaunch relaunch, string resultFile)
        {
            Log.Add("start " + relaunch);
            if (StartFailure != null)
            {
                throw StartFailure;
            }

            Started = (prepared, version, processId, relaunch, resultFile);
        }
    }

    static class UpdateFakes
    {
        public static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);

        /// <summary>A checker running 1.1.1.0, as <see cref="Runner.Version"/> reports four parts.</summary>
        public static UpdateChecker Checker(FakeReleaseSource source, FakeUpdateState state, string current = "1.1.1.0", Func<DateTimeOffset>? now = null)
        {
            return new UpdateChecker(source, state, Version.Parse(current), now ?? (() => Now));
        }

        public const string MsiUrl = "https://github.com/andrewralon/keycuts/releases/download/v1.2.0/keycuts-setup-x64.msi";

        public const string SumsUrl = "https://github.com/andrewralon/keycuts/releases/download/v1.2.0/SHA256SUMS.txt";

        /// <summary>A 1.2.0 release with the x64 MSI and its checksum, as the downloader serves them.</summary>
        public static LatestRelease ReleaseWithInstaller(FakeDownloader downloader, byte[]? msi = null, string notes = "", string? sumsFor = null)
        {
            msi ??= new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3 };
            downloader.Files[MsiUrl] = msi;
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(msi)).ToLowerInvariant();
            downloader.Files[SumsUrl] = System.Text.Encoding.UTF8.GetBytes(
                "0000000000000000000000000000000000000000000000000000000000000000  keycuts-setup-arm64.msi\n" +
                hash + "  " + (sumsFor ?? "keycuts-setup-x64.msi") + "\n");
            return new LatestRelease("v1.2.0", "https://github.com/andrewralon/keycuts/releases/tag/v1.2.0",
                new[] { new ReleaseAsset("keycuts-setup-x64.msi", MsiUrl), new ReleaseAsset("SHA256SUMS.txt", SumsUrl) }, notes);
        }
    }
}
