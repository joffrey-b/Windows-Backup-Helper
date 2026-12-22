using System.Text;
using WindowsBackupHelper.Core.Robocopy;

namespace WindowsBackupHelper.Core.Execution;

/// <summary>Follows a Robocopy log while it is being written, reading only what was added since
/// the last look rather than the whole file every time.</summary>
internal sealed class RobocopyLogTail(string logPath)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private long _position;
    private Decoder? _decoder;

    public RobocopyLiveProgressCounter Counter { get; } = new();

    public async Task ReadNewAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(logPath))
        {
            return;
        }

        await using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (_decoder is null)
        {
            if (stream.Length < 2)
            {
                return;
            }

            _decoder = await DetectEncodingAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        stream.Position = _position;
        var chars = new char[_buffer.Length + 1];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _position += bytesRead;
            var charCount = _decoder.GetChars(_buffer, 0, bytesRead, chars, 0);
            Counter.Feed(chars.AsSpan(0, charCount));
        }
    }

    /// <summary>/UNILOG writes UTF-16LE with a byte order mark; /UNILOG+ to a new file has been
    /// seen to write single-byte text without one (see JobExecutionService).</summary>
    private async Task<Decoder> DetectEncodingAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var mark = new byte[2];
        await stream.ReadExactlyAsync(mark, cancellationToken).ConfigureAwait(false);
        if (mark is [0xFF, 0xFE])
        {
            _position = 2;
            return Encoding.Unicode.GetDecoder();
        }

        return Encoding.Latin1.GetDecoder();
    }
}
