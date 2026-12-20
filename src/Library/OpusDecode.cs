using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BackstagePass.Library;

/// <summary>
/// Decodes Ogg Opus files (.opus) to 16-bit PCM WAV with the managed Concentus decoder. The game's FMOD build
/// has no Opus codec (FMOD_ERR_FORMAT), so Opus stems are converted once and FMOD plays the WAV.
/// Handles pre-skip, end trimming (final granule position) and the header's output gain.
/// </summary>
public static class OpusDecode
{
    public readonly struct Result
    {
        public readonly long Frames;        // per channel, at 48 kHz
        public readonly int Channels;
        public readonly long GranuleFrames; // final granule - pre-skip (what the Ogg headers say the length is)
        public readonly int BadPackets;
        public Result(long frames, int channels, long granuleFrames, int badPackets)
        { Frames = frames; Channels = channels; GranuleFrames = granuleFrames; BadPackets = badPackets; }
        public long DurationMs => Frames * 1000 / 48000;
    }

    const int Rate = 48000;
    const int MaxFrame = 5760; // 120 ms at 48 kHz, the longest Opus packet

    /// <summary>Decodes <paramref name="opusPath"/> into a WAV file at <paramref name="wavPath"/> (written as .tmp, then moved).</summary>
    public static Result ToWav(string opusPath, string wavPath)
    {
        var tmp = wavPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
        try
        {
            Result r;
            using (var input = new FileStream(opusPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
                r = Decode(input, output);
            File.Move(tmp, wavPath, true);
            return r;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>Decodes an Ogg Opus stream into a seekable WAV output stream.</summary>
    public static Result Decode(Stream input, Stream output)
    {
        var ogg = new OggPacketReader(input);
        var head = ogg.NextPacket() ?? throw new InvalidDataException("empty file");
        if (head.Length < 19 || Encoding.ASCII.GetString(head, 0, 8) != "OpusHead") throw new InvalidDataException("not an Ogg Opus file");
        int channels = head[9];
        int preSkip = BitConverter.ToUInt16(head, 10);
        short gainQ8 = BitConverter.ToInt16(head, 16);
        int family = head[18];
        if (channels < 1) throw new InvalidDataException("0 channels");
        if (family != 0 && channels > 2) throw new NotSupportedException($"Opus channel mapping family {family} with {channels} channels");
        if (family == 0 && channels > 2) throw new InvalidDataException("mapping family 0 allows at most 2 channels");
        // Family 1 with 1-2 channels is laid out like family 0 (one stream).

        var tags = ogg.NextPacket(); // OpusTags (ignored)
        if (tags == null) throw new InvalidDataException("no OpusTags header");

#pragma warning disable CS0618 // the Structs decoder is the managed one (the factory may try a native libopus first)
        var dec = new Concentus.Structs.OpusDecoder(Rate, channels);
#pragma warning restore CS0618
        float gain = gainQ8 == 0 ? 1f : (float)Math.Pow(10, gainQ8 / (20.0 * 256));

        var w = new BinaryWriter(output);
        WriteWavHeader(w, channels, 0);
        var pcm = new short[MaxFrame * channels];
        var bytes = new byte[MaxFrame * channels * 2];
        long written = 0; int skip = preSkip, bad = 0;

        byte[] packet;
        while ((packet = ogg.NextPacket()) != null)
        {
            if (packet.Length == 0) continue;
            int n;
            try { n = dec.Decode(packet, pcm.AsSpan(), MaxFrame, false); }
            catch (Exception) { n = -1; }
            if (n < 0)
            {
                // Corrupt packet: let the decoder conceal it (packet loss concealment) to keep the timing.
                bad++;
                try { n = dec.Decode(ReadOnlySpan<byte>.Empty, pcm.AsSpan(), Math.Max(dec.LastPacketDuration, 960), false); } catch { n = 0; }
                if (n < 0) n = 0;
            }
            int start = Math.Min(skip, n);
            skip -= start;
            int frames = n - start;
            if (frames <= 0) continue;
            if (gain != 1f)
                for (int i = start * channels, e = n * channels; i < e; i++)
                    pcm[i] = (short)Math.Clamp((int)Math.Round(pcm[i] * gain), short.MinValue, short.MaxValue);
            Buffer.BlockCopy(pcm, start * channels * 2, bytes, 0, frames * channels * 2);
            w.Write(bytes, 0, frames * channels * 2);
            written += frames;
        }

        // End trimming: the last page's granule position is the true sample count (plus pre-skip).
        long granuleFrames = ogg.LastGranule >= 0 ? Math.Max(0, ogg.LastGranule - preSkip) : -1;
        if (granuleFrames >= 0 && written > granuleFrames) written = granuleFrames;
        w.Flush();
        output.SetLength(44 + written * channels * 2);
        output.Position = 0;
        WriteWavHeader(w, channels, written);
        w.Flush();
        return new Result(written, channels, granuleFrames, bad);
    }

    static void WriteWavHeader(BinaryWriter w, int channels, long frames)
    {
        long data = frames * channels * 2;
        w.Write("RIFF"u8); w.Write((uint)Math.Min(uint.MaxValue, 36 + data)); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(Rate); w.Write(Rate * channels * 2);
        w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write((uint)Math.Min(uint.MaxValue - 36, data));
    }

    /// <summary>Minimal Ogg demuxer: packets of the first logical stream, in order.</summary>
    sealed class OggPacketReader
    {
        readonly Stream _s;
        readonly byte[] _hdr = new byte[27];
        readonly byte[] _segs = new byte[255];
        readonly Queue<byte[]> _ready = new();
        readonly MemoryStream _partial = new();
        int _serial = -1;
        bool _eof;
        public long LastGranule = -1;

        public OggPacketReader(Stream s) { _s = s; }

        public byte[] NextPacket()
        {
            while (_ready.Count == 0)
            {
                if (_eof || !ReadPage()) { _eof = true; return null; }
            }
            return _ready.Dequeue();
        }

        bool ReadPage()
        {
            if (!ReadExact(_hdr, 27)) return false;
            if (_hdr[0] != 'O' || _hdr[1] != 'g' || _hdr[2] != 'g' || _hdr[3] != 'S')
            {
                if (!Resync()) return false;
            }
            byte type = _hdr[5];
            long granule = BitConverter.ToInt64(_hdr, 6);
            int serial = BitConverter.ToInt32(_hdr, 14);
            int nsegs = _hdr[26];
            if (!ReadExact(_segs, nsegs)) return false;
            int body = 0;
            for (int i = 0; i < nsegs; i++) body += _segs[i];
            var data = new byte[body];
            if (!ReadExact(data, body)) return false;

            if (_serial == -1) _serial = serial;
            if (serial != _serial) return true; // other logical stream: skip
            if ((type & 1) == 0 && _partial.Length > 0) _partial.SetLength(0); // continuation expected but not flagged: drop the fragment
            if (granule != -1) LastGranule = granule;

            int off = 0;
            for (int i = 0; i < nsegs; i++)
            {
                _partial.Write(data, off, _segs[i]);
                off += _segs[i];
                if (_segs[i] < 255)
                {
                    _ready.Enqueue(_partial.ToArray());
                    _partial.SetLength(0);
                }
            }
            return true;
        }

        // Corrupt data: scan forward for the next "OggS" capture pattern and re-read the header from there.
        bool Resync()
        {
            var win = new byte[4];
            Array.Copy(_hdr, 1, win, 0, 3);
            int b, have = 3;
            while ((b = _s.ReadByte()) >= 0)
            {
                if (have < 4) win[have++] = (byte)b;
                else { win[0] = win[1]; win[1] = win[2]; win[2] = win[3]; win[3] = (byte)b; }
                if (have == 4 && win[0] == 'O' && win[1] == 'g' && win[2] == 'g' && win[3] == 'S')
                {
                    Array.Copy(win, _hdr, 4);
                    _partial.SetLength(0);
                    for (int i = 4; i < 27; i++) { int c = _s.ReadByte(); if (c < 0) return false; _hdr[i] = (byte)c; }
                    return true;
                }
            }
            return false;
        }

        bool ReadExact(byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = _s.Read(buf, got, n - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }
    }
}
