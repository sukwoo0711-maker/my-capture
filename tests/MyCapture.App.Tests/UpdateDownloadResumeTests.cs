using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MyCapture.App.Updates;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A 130 MB installer over a slow or broken line: only a line that brings nothing is given up, and the
/// next attempt asks for the missing part. No request leaves this process.
/// </summary>
public sealed class UpdateDownloadResumeTests : IDisposable
{
    private const int Piece = 1024;
    private static readonly UpdateVersion Version = new(9, 9, 9);
    private static readonly TimeSpan Limit = new UpdateServiceOptions().StallTimeout;

    private readonly string _root = OwnedTestDirectory.Create("u-");
    private readonly ManualTime _time = new();
    private readonly Server _server = new();
    private readonly HttpClient _client;
    private readonly GitHubUpdateService _service;

    public UpdateDownloadResumeTests()
    {
        _client = new HttpClient(_server);
        _service = new GitHubUpdateService(_client, new UpdateServiceOptions { Time = _time });
    }

    public void Dispose()
    {
        _service.Dispose();
        _client.Dispose();
        OwnedTestDirectory.Delete(_root);
    }

    [Fact]
    public async Task ASlowLineIsNeverCutOffWhilePiecesKeepArriving()
    {
        // Eight pieces 50 seconds apart: nearly seven minutes for one download.
        _server.Arrive = (_, _) => { _time.Advance(TimeSpan.FromSeconds(50)); return Task.CompletedTask; };

        StagedUpdateResult result = await Download();

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(_server.Installer, File.ReadAllBytes(result.VerifiedPackage!.InstallerPath));
    }

    [Theory]
    [InlineData(true, '0')]
    [InlineData(false, 'f')]
    public async Task ADownloadThatBrokeOffContinuesWhereItStopped(bool silent, char name)
    {
        await BreakOff(silent);
        string session = Assert.Single(Directory.GetDirectories(_root));
        Assert.Equal(3 * Piece, new FileInfo(Path.Combine(session, UpdatePaths.InstallerName(Version) + UpdatePaths.PartialSuffix)).Length);
        Assert.False(File.Exists(Path.Combine(session, UpdatePaths.InstallerName(Version))));
        // The next attempt's own folder is listed after "000…" and before "fff…".
        Directory.Move(session, Path.Combine(_root, "update-9.9.9-" + new string(name, 32)));

        StagedUpdateResult result = await Download();

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal([null, 3L * Piece], _server.Starts);
        Assert.Equal(_server.Installer, File.ReadAllBytes(result.VerifiedPackage!.InstallerPath));
        Assert.Equal(result.VerifiedPackage.StagingDirectory, Assert.Single(Directory.GetDirectories(_root)));
        Assert.Equal(2, Directory.GetFiles(result.VerifiedPackage.StagingDirectory).Length);
    }

    [Fact]
    public async Task AServerThatIgnoresTheRangeSendsTheWholeFileAgain()
    {
        await BreakOff();
        _server.Answer = _ => _server.Serve(null);

        StagedUpdateResult result = await Download();

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal([null, 3L * Piece], _server.Starts);
        Assert.Equal(_server.Installer, File.ReadAllBytes(result.VerifiedPackage!.InstallerPath));
    }

    [Fact]
    public async Task AReplacedInstallerStartsOver()
    {
        await BreakOff();
        _server.Installer = [.. _server.Installer.Reverse()];

        StagedUpdateResult result = await Download();

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal([null, null], _server.Starts);
        Assert.Equal(_server.Installer, File.ReadAllBytes(result.VerifiedPackage!.InstallerPath));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable)]
    [InlineData(HttpStatusCode.PartialContent)] // The wrong part of the file.
    public async Task AServerThatCannotContinueMakesTheNextAttemptStartOver(HttpStatusCode code)
    {
        await BreakOff();
        _server.Answer = start => code == HttpStatusCode.PartialContent ? _server.Serve(start + 1) : new HttpResponseMessage(code);
        Assert.Equal(UpdateErrorKind.StagingError, (await Download()).ErrorKind);
        Assert.Empty(Directory.GetDirectories(_root));

        _server.Answer = null;
        StagedUpdateResult result = await Download();

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal([null, 3L * Piece, null], _server.Starts);
    }

    [Fact]
    public async Task APartThatDoesNotMatchTheChecksumIsNeverInstalledOrKept()
    {
        await BreakOff();
        string partial = Assert.Single(Directory.GetFiles(_root, "*" + UpdatePaths.PartialSuffix, SearchOption.AllDirectories));
        byte[] damaged = File.ReadAllBytes(partial);
        damaged[Piece] ^= 1;
        File.WriteAllBytes(partial, damaged);

        Assert.Equal(UpdateErrorKind.HashMismatch, (await Download()).ErrorKind);
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task AFullDiskIsNamedAndLeavesNothingBehind()
    {
        _server.Arrive = (piece, _) => piece < 3 ? Task.CompletedTask
            : throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));

        Assert.Equal(UpdateErrorKind.DiskFull, (await Download()).ErrorKind);
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task CancellingLeavesNothingBehind()
    {
        using var cancel = new CancellationTokenSource();
        _server.Arrive = (piece, _) => { if (piece == 3) cancel.Cancel(); return Task.CompletedTask; };

        Assert.Equal(UpdateErrorKind.Cancelled, (await Download(cancel.Token)).ErrorKind);
        Assert.Empty(Directory.GetDirectories(_root));
    }

    /// <summary>Three of eight pieces arrive, then the line goes silent or the connection is reset.</summary>
    private async Task BreakOff(bool silent = true)
    {
        bool early = false;
        _server.Arrive = async (piece, token) =>
        {
            if (piece < 3) return;
            if (!silent) throw new IOException("The connection was reset.");
            _time.Advance(Limit - TimeSpan.FromSeconds(1));
            early = token.IsCancellationRequested;
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(Timeout.Infinite, token);
        };
        StagedUpdateResult result = await Download();
        Assert.Equal(silent ? UpdateErrorKind.Stalled : UpdateErrorKind.DownloadFailed, result.ErrorKind);
        Assert.False(early);
        _server.Arrive = (_, _) => Task.CompletedTask;
    }

    private Task<StagedUpdateResult> Download(CancellationToken token = default)
    {
        string name = UpdatePaths.InstallerName(Version);
        const string releases = "https://github.com/sukwoo0711-maker/my-capture/releases/";
        return _service.DownloadAndStageAsync(new UpdatePackageInfo(Version, "MyCapture 9.9.9", "", new Uri(releases + "tag/v9.9.9"),
            DateTimeOffset.UnixEpoch, name, new Uri(releases + "download/v9.9.9/" + name), _server.Installer.Length,
            new Uri(releases + "download/v9.9.9/" + UpdatePaths.ChecksumName), "v9.9.9"), _root, cancellationToken: token);
    }

    /// <summary>GitHub as the updater sees it: every download is redirected once to the file host.</summary>
    private sealed class Server : HttpMessageHandler
    {
        internal byte[] Installer = Enumerable.Range(0, 8 * Piece).Select(value => (byte)(value * 31 + value / 251)).ToArray();

        /// <summary>The first byte each installer request asked for; null asked for the whole file.</summary>
        internal readonly List<long?> Starts = [];

        /// <summary>Runs before each piece of the installer arrives.</summary>
        internal Func<int, CancellationToken, Task> Arrive = (_, _) => Task.CompletedTask;
        internal Func<long?, HttpResponseMessage>? Answer;

        internal HttpResponseMessage Serve(long? start)
        {
            var response = new HttpResponseMessage(start is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new Body(Installer[(int)(start ?? 0)..], this)),
            };
            if (start is { } from) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, Installer.Length - 1, Installer.Length);
            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            string file = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.Host == "github.com")
            {
                response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri("https://objects.githubusercontent.com/assets/" + file);
            }
            else if (file == UpdatePaths.ChecksumName)
            {
                response = new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent($"{Convert.ToHexStringLower(SHA256.HashData(Installer))}  {UpdatePaths.InstallerName(Version)}\n") };
            }
            else
            {
                long? start = request.Headers.Range?.Ranges.Single().From;
                Starts.Add(start);
                response = Answer?.Invoke(start) ?? Serve(start);
            }
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class Body(byte[] bytes, Server server) : Stream
    {
        private int _sent, _piece;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_sent == bytes.Length) return 0;
            await server.Arrive(_piece++, token);
            token.ThrowIfCancellationRequested();
            int count = Math.Min(Math.Min(Piece, buffer.Length), bytes.Length - _sent);
            bytes.AsMemory(_sent, count).CopyTo(buffer);
            _sent += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A clock moved by hand; a timer that comes due runs inside <see cref="Advance"/>.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _now;

        internal void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (_timers)
            {
                _now += by;
                due = _timers.Where(timer => timer.Due <= _now).ToArray();
                foreach (ManualTimer timer in due) timer.Due = TimeSpan.MaxValue;
            }
            foreach (ManualTimer timer in due) timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_timers) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            internal TimeSpan Due = TimeSpan.MaxValue;
            internal void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._timers) Due = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : owner._now + dueTime;
                return true;
            }

            public void Dispose() { lock (owner._timers) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }
}
