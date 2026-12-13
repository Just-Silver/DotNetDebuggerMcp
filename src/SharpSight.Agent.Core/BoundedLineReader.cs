using System.Text;

namespace SharpSight.Agent.Core;

/// <summary>
/// 以有界缓冲读取一行 UTF-8 文本。超过 maxBytes 立即抛错，不会先分配无限长消息再检查。
/// 读取时保留同一流中换行后的剩余字节，供下一次调用使用。
/// </summary>
public sealed class BoundedLineReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[4096];
    private readonly MemoryStream _line = new();
    private int _position;
    private int _length;
    private bool _eof;

    public async Task<string?> ReadLineAsync(int maxBytes, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_position >= _length)
            {
                if (_eof) return _line.Length == 0 ? null : Decode();
                _length = await stream.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_length == 0)
                {
                    _eof = true;
                    return _line.Length == 0 ? null : Decode();
                }
            }

            var newline = Array.IndexOf(_buffer, (byte)'\n', _position, _length - _position);
            if (newline >= 0)
            {
                _line.Write(_buffer, _position, newline - _position);
                _position = newline + 1;
                if (_line.Length > maxBytes)
                    throw OversizedLine(maxBytes);
                return Decode();
            }

            _line.Write(_buffer, _position, _length - _position);
            _position = _length;
            if (_line.Length > maxBytes)
                throw OversizedLine(maxBytes);
        }
    }

    private string Decode()
    {
        var bytes = _line.ToArray();
        _line.SetLength(0);
        var length = bytes.Length;
        if (length > 0 && bytes[length - 1] == (byte)'\r') length--;
        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    private AgentException OversizedLine(int maxBytes)
    {
        _line.SetLength(0);
        return new AgentException($"消息超过上限 {maxBytes} 字节，连接已关闭。", AgentOutcome.Rejected);
    }
}
