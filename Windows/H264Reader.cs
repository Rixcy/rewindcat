namespace Reelback;

// FFmpeg inserts one access unit delimiter (AUD) before each picture. A pipe
// read need not end at a NAL boundary, and a picture can have many slices.
internal sealed class H264Reader(Action<byte[], bool> emit)
{
    private const int Limit = 2 * 1024 * 1024;
    private byte[] pending = new byte[64 * 1024];
    private int length;
    private bool delimited, sps, pps, slice, idr, synchronized;

    public void Push(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            // Inspect the header byte after 00 00 01 or 00 00 00 01, even
            // when the prefix straddles two reads. Escaped payloads cannot match.
            if (length >= 3 && pending[length - 1] == 1 && pending[length - 2] == 0 && pending[length - 3] == 0)
            {
                switch (value & 31)
                {
                    case 9: NextPicture(); break;
                    case 7: sps = true; break;
                    case 8: pps = true; break;
                    case 5: idr = slice = true; break;
                    case 1: slice = true; break;
                }
            }
            if (length == Limit) throw new InvalidDataException("Video frame exceeds the capture limit.");
            if (length == pending.Length) Array.Resize(ref pending, length * 2);
            pending[length++] = value;
        }
    }

    private void NextPicture()
    {
        int prefix = length >= 4 && pending[length - 4] == 0 ? 4 : 3;
        int end = length - prefix;
        if (delimited && slice && (synchronized || (idr && sps && pps)))
        {
            if (idr && !(sps && pps)) throw new InvalidDataException("Missing video headers.");
            emit(pending.AsSpan(0, end).ToArray(), idr);
            synchronized = true;
        }

        // Keep the new AUD. Never flush the unfinished tail of a killed pipe.
        pending.AsSpan(end, prefix).CopyTo(pending);
        length = prefix;
        delimited = true;
        sps = pps = slice = idr = false;
    }
}
