using System;
using System.IO;
using System.Text;

namespace BackstagePass.Library;

/// <summary>Cheap duration probing for Ogg Vorbis / Ogg Opus files (no decoding).</summary>
public static class AudioInfo
{
    public static long DurationMs(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".ogg" && ext != ".opus") return 0;
            using var f = File.OpenRead(path);
            var head = new byte[Math.Min(f.Length, 4096)];
            f.Read(head, 0, head.Length);

            long rate; long preSkip = 0;
            int vorbis = IndexOf(head, Encoding.ASCII.GetBytes("\x01vorbis"));
            int opus = IndexOf(head, Encoding.ASCII.GetBytes("OpusHead"));
            if (vorbis >= 0) rate = BitConverter.ToUInt32(head, vorbis + 12);
            else if (opus >= 0) { rate = 48000; preSkip = BitConverter.ToUInt16(head, opus + 10); }
            else return 0;
            if (rate <= 0) return 0;

            // Last Ogg page carries the final granule position.
            int tailLen = (int)Math.Min(f.Length, 65536);
            var tail = new byte[tailLen];
            f.Position = f.Length - tailLen;
            f.Read(tail, 0, tailLen);
            for (int i = tailLen - 27; i >= 0; i--)
            {
                if (tail[i] == 'O' && tail[i + 1] == 'g' && tail[i + 2] == 'g' && tail[i + 3] == 'S')
                {
                    long granule = BitConverter.ToInt64(tail, i + 6);
                    if (granule <= 0) continue;
                    return (granule - preSkip) * 1000 / rate;
                }
            }
        }
        catch { }
        return 0;
    }

    static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && hay[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }
}
