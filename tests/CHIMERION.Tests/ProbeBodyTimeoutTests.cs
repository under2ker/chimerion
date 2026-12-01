using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Сервер, который начал ответ и замолчал, не держит проверку дольше срока (журнал 01.12: 300 с).</summary>
public class ProbeBodyTimeoutTests
{
    /// <summary>Отдает несколько байт и дальше молчит, пока не отменят.</summary>
    private sealed class StallingStream : Stream
    {
        private bool _sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent) { _sent = true; "HTTP"u8.CopyTo(buffer.Span); return 4; }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Stalled_body_ends_with_timeout()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<TimeoutException>(() =>
            ServerChecker.ReadBodyAsync(new StallingStream(), 1024, TimeSpan.FromMilliseconds(300), default));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), sw.Elapsed.ToString());
        Assert.Contains("не дослал", e.Message);
    }

    [Fact]
    public async Task Normal_body_is_read_up_to_limit()
    {
        var data = new byte[5000];
        new Random(1).NextBytes(data);
        var (buf, len) = await ServerChecker.ReadBodyAsync(new MemoryStream(data), 4096, TimeSpan.FromSeconds(5), default);
        Assert.Equal(4096, len);
        Assert.Equal(data[..4096], buf[..len]);
    }

    [Fact]
    public async Task Outer_cancel_is_not_turned_into_timeout()
    {
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ServerChecker.ReadBodyAsync(new StallingStream(), 1024, TimeSpan.FromSeconds(30), cts.Token));
    }
}
