namespace VirtualWheelClient;

/// <summary>
/// Parser for the 22-byte iBus-like frames sent by the Arduino firmware:
///
///   byte  0      0x16 (frame length in bytes)
///   byte  1      0x40 (command)
///   byte  2..19  nine 16-bit little-endian channels (CH1..CH9)
///   byte 20..21  checksum = (0xFFFF - sum(bytes 0..19)) &amp; 0xFFFF, little-endian
///
/// The parser is byte-stream based, tolerates garbage and split reads, and
/// resynchronises on the next valid frame.
/// </summary>
internal sealed class IbusReader
{
    public const int FrameLength = 22;
    public const int ChannelCount = WheelProtocol.ChannelCount;
    public const byte HeaderLength = 0x16;
    public const byte HeaderCommand = 0x40;

    private const int PayloadEnd = 20; // checksum starts here

    private readonly List<byte> _buffer = new(FrameLength * 2);
    private readonly ushort[] _lastChannels = new ushort[ChannelCount];

    /// <summary>Number of checksum-valid frames parsed since creation.</summary>
    public long ValidFrames { get; private set; }

    /// <summary>Number of bytes discarded while hunting for a valid frame.</summary>
    public long BadBytes { get; private set; }

    /// <summary>Channels of the most recently parsed valid frame (CH1 at index 0).</summary>
    public ReadOnlySpan<ushort> LastChannels => _lastChannels;

    /// <summary>Drop any partial frame; counters are kept.</summary>
    public void ResetBuffer()
    {
        _buffer.Clear();
    }

    /// <summary>
    /// Feeds received bytes into the parser and returns how many complete,
    /// checksum-valid frames were parsed. <see cref="LastChannels"/> then holds
    /// the newest one.
    /// </summary>
    public int Feed(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            _buffer.Add(b);
        }

        return Drain();
    }

    private int Drain()
    {
        int frames = 0;

        while (true)
        {
            if (_buffer.Count < 2)
            {
                break;
            }

            // Need the 0x16 0x40 header at the front of the buffer.
            if (_buffer[0] != HeaderLength || _buffer[1] != HeaderCommand)
            {
                int nextHeader = -1;
                for (int i = 1; i < _buffer.Count; i++)
                {
                    if (_buffer[i] == HeaderLength)
                    {
                        nextHeader = i;
                        break;
                    }
                }

                if (nextHeader < 0)
                {
                    BadBytes += _buffer.Count;
                    _buffer.Clear();
                    break;
                }

                BadBytes += nextHeader;
                _buffer.RemoveRange(0, nextHeader);
                continue;
            }

            if (_buffer.Count < FrameLength)
            {
                break;
            }

            int sum = 0;
            for (int i = 0; i < PayloadEnd; i++)
            {
                sum += _buffer[i];
            }

            int expected = (0xFFFF - sum) & 0xFFFF;
            int actual = _buffer[20] | (_buffer[21] << 8);

            if (expected != actual)
            {
                // Not a real frame. Drop one byte and resynchronise.
                BadBytes++;
                _buffer.RemoveRange(0, 1);
                continue;
            }

            for (int channel = 0; channel < ChannelCount; channel++)
            {
                int offset = 2 + (channel * 2);
                _lastChannels[channel] = (ushort)(_buffer[offset] | (_buffer[offset + 1] << 8));
            }

            ValidFrames++;
            frames++;
            _buffer.RemoveRange(0, FrameLength);
        }

        return frames;
    }
}
