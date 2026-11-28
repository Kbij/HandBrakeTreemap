using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HandBrakeTreemap.Services;

/// <summary>What <see cref="MkvProbe"/> found in a Matroska file's headers.</summary>
public sealed record MkvInfo(
    string? CodecId,          // e.g. "V_MPEGH/ISO/HEVC"
    string? FourCC,           // only for V_MS/VFW/FOURCC (e.g. "XVID")
    int Width,
    int Height,
    double? DurationSeconds,
    string? WritingApp,       // e.g. "HandBrake 1.8.2 2024080200"
    int AudioTracks,
    string? Error,
    IReadOnlyList<int>? AudioChannels = null) // channels per audio track, in track order (0 = unknown)
{
    public bool Ok => Error == null && CodecId != null;
    public string CodecName => Error != null ? "onleesbaar" : MkvProbe.FriendlyName(CodecId, FourCC);
    public bool IsHevc => MkvProbe.IsHevc(CodecId, FourCC);

    /// <summary>H.265, AV1 or H.266: already efficient, re-converting won't help much.</summary>
    public bool IsModern => IsHevc || CodecId is "V_AV1" or "V_MPEGI/ISO/VVC";

    public string Resolution => Width > 0 && Height > 0 ? $"{Width}×{Height}" : "";
}

/// <summary>
/// Reads the video codec of a .mkv/.webm straight from its EBML headers — no ffmpeg/HandBrake.
/// Only the header elements are read (EBML header, Segment → SeekHead/Info/Tracks), normally
/// a few KB at the start of the file; if Tracks sits elsewhere the SeekHead points to it.
/// </summary>
public static class MkvProbe
{
    // Element IDs (with their length marker bits, as in the spec).
    private const uint IdEbml = 0x1A45DFA3, IdDocType = 0x4282;
    private const uint IdSegment = 0x18538067;
    private const uint IdSeekHead = 0x114D9B74, IdSeek = 0x4DBB, IdSeekId = 0x53AB, IdSeekPos = 0x53AC;
    private const uint IdInfo = 0x1549A966, IdTimestampScale = 0x2AD7B1, IdDuration = 0x4489, IdWritingApp = 0x5741;
    private const uint IdTracks = 0x1654AE6B, IdTrackEntry = 0xAE, IdTrackType = 0x83, IdCodecId = 0x86,
                       IdCodecPrivate = 0x63A2, IdVideo = 0xE0, IdPixelWidth = 0xB0, IdPixelHeight = 0xBA,
                       IdAudio = 0xE1, IdChannels = 0x9F;
    private const uint IdCluster = 0x1F43B675;

    private const long MaxHeaderElement = 16 * 1024 * 1024; // sanity limit for Info/Tracks/SeekHead

    public static MkvInfo Probe(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                          FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
            return new Parser(fs).Run();
        }
        catch (Exception ex)
        {
            return new MkvInfo(null, null, 0, 0, null, null, 0, ex.Message);
        }
    }

    public static bool IsHevc(string? codecId, string? fourCC) =>
        codecId == "V_MPEGH/ISO/HEVC" ||
        (codecId == "V_MS/VFW/FOURCC" && fourCC?.ToUpperInvariant() is "HEVC" or "H265" or "HVC1" or "HEV1" or "X265");

    public static string FriendlyName(string? codecId, string? fourCC)
    {
        if (codecId == null) return "geen videospoor";
        if (codecId == "V_MS/VFW/FOURCC")
        {
            var f = fourCC?.ToUpperInvariant() ?? "";
            return f switch
            {
                "XVID" or "DIVX" or "DX50" or "DIV3" or "FMP4" or "MP4V" => $"MPEG-4 ASP ({fourCC})",
                "H264" or "AVC1" or "X264" => $"H.264 ({fourCC})",
                "HEVC" or "H265" or "HVC1" or "HEV1" or "X265" => $"H.265 ({fourCC})",
                "WMV3" or "WVC1" or "WMV2" or "WMV1" => $"WMV/VC-1 ({fourCC})",
                "MJPG" => "Motion JPEG",
                "" => "VfW (onbekend)",
                _ => $"VfW {fourCC}"
            };
        }
        return codecId switch
        {
            "V_MPEGH/ISO/HEVC" => "H.265 / HEVC",
            "V_MPEG4/ISO/AVC" => "H.264 / AVC",
            "V_AV1" => "AV1",
            "V_MPEGI/ISO/VVC" => "H.266 / VVC",
            "V_VP9" => "VP9",
            "V_VP8" => "VP8",
            "V_MPEG2" => "MPEG-2",
            "V_MPEG1" => "MPEG-1",
            "V_MPEG4/ISO/ASP" or "V_MPEG4/ISO/SP" or "V_MPEG4/ISO/AP" => "MPEG-4 ASP (XviD/DivX)",
            "V_MPEG4/MS/V3" => "MS MPEG-4 v3 (DivX 3)",
            "V_THEORA" => "Theora",
            "V_PRORES" => "ProRes",
            "V_FFV1" => "FFV1",
            "V_UNCOMPRESSED" => "ongecomprimeerd",
            _ when codecId.StartsWith("V_REAL/", StringComparison.Ordinal) => "RealVideo",
            _ when codecId.StartsWith("V_QUICKTIME", StringComparison.Ordinal) => "QuickTime",
            _ => codecId
        };
    }

    private sealed class Parser
    {
        private readonly Stream _s;
        private readonly byte[] _buf = new byte[8];

        private string? _codecId, _fourCC, _writingApp;
        private int _width, _height, _audio;
        private readonly List<int> _channels = new();
        private double? _durationRaw;
        private ulong _timestampScale = 1_000_000;
        private bool _gotTracks, _gotInfo, _haveVideo;

        public Parser(Stream s) => _s = s;

        public MkvInfo Run()
        {
            if (!ReadHeader(0, out var id, out var size, out var data) || id != IdEbml)
                return Fail("geen Matroska-bestand");

            string? docType = null;
            foreach (var (cid, csize, cdata) in Children(data, data + size))
                if (cid == IdDocType) docType = ReadString(cdata, csize);
            if (docType != null && docType != "matroska" && docType != "webm")
                return Fail($"onbekend DocType '{docType}'");

            if (!ReadHeader(data + size, out id, out size, out var segData) || id != IdSegment)
                return Fail("geen Segment gevonden");
            long segEnd = size < 0 ? _s.Length : Math.Min(_s.Length, segData + size);

            long? tracksAt = null, infoAt = null;
            long pos = segData;
            for (int guard = 0; guard < 4096 && pos < segEnd && !(_gotTracks && _gotInfo); guard++)
            {
                if (!ReadHeader(pos, out id, out size, out data)) break;
                if (id == IdCluster) break;              // media data starts: stop walking
                if (size < 0) break;                     // unknown size outside a cluster: can't skip

                if (size <= MaxHeaderElement)
                {
                    if (id == IdSeekHead) ReadSeekHead(data, data + size, segData, ref tracksAt, ref infoAt);
                    else if (id == IdInfo && !_gotInfo) ReadInfo(data, data + size);
                    else if (id == IdTracks && !_gotTracks) ReadTracks(data, data + size);
                }
                pos = data + size;
            }

            // Tracks/Info after the clusters (e.g. some live-written files): follow the SeekHead.
            if (!_gotTracks && tracksAt is long t && ReadHeader(t, out id, out size, out data)
                && id == IdTracks && size is >= 0 and <= MaxHeaderElement)
                ReadTracks(data, data + size);
            if (!_gotInfo && infoAt is long i && ReadHeader(i, out id, out size, out data)
                && id == IdInfo && size is >= 0 and <= MaxHeaderElement)
                ReadInfo(data, data + size);

            if (!_gotTracks) return Fail("geen track-informatie gevonden");

            double? seconds = _durationRaw is double d ? d * _timestampScale / 1e9 : null;
            return new MkvInfo(_codecId, _fourCC, _width, _height, seconds, _writingApp, _audio, null, _channels);
        }

        private MkvInfo Fail(string why) => new(null, null, 0, 0, null, null, 0, why);

        private void ReadSeekHead(long start, long end, long segData, ref long? tracksAt, ref long? infoAt)
        {
            foreach (var (id, size, data) in Children(start, end))
            {
                if (id != IdSeek) continue;
                uint target = 0;
                long? at = null;
                foreach (var (cid, csize, cdata) in Children(data, data + size))
                {
                    if (cid == IdSeekId && csize is > 0 and <= 4) target = (uint)ReadUInt(cdata, csize);
                    else if (cid == IdSeekPos && csize is > 0 and <= 8) at = segData + (long)ReadUInt(cdata, csize);
                }
                if (target == IdTracks) tracksAt ??= at;
                else if (target == IdInfo) infoAt ??= at;
            }
        }

        private void ReadInfo(long start, long end)
        {
            _gotInfo = true;
            foreach (var (id, size, data) in Children(start, end))
            {
                if (id == IdTimestampScale && size is > 0 and <= 8) _timestampScale = Math.Max(1, ReadUInt(data, size));
                else if (id == IdDuration && size is 4 or 8) _durationRaw = ReadFloat(data, size);
                else if (id == IdWritingApp) _writingApp = ReadString(data, size);
            }
        }

        private void ReadTracks(long start, long end)
        {
            _gotTracks = true;
            foreach (var (id, size, data) in Children(start, end))
            {
                if (id != IdTrackEntry) continue;
                ulong type = 0;
                string? codec = null;
                long privAt = -1, privSize = 0;
                int w = 0, h = 0, ch = 0;
                foreach (var (cid, csize, cdata) in Children(data, data + size))
                {
                    switch (cid)
                    {
                        case IdTrackType when csize is > 0 and <= 8: type = ReadUInt(cdata, csize); break;
                        case IdCodecId: codec = ReadString(cdata, csize); break;
                        case IdCodecPrivate: privAt = cdata; privSize = csize; break;
                        case IdVideo:
                            foreach (var (vid, vsize, vdata) in Children(cdata, cdata + csize))
                            {
                                if (vid == IdPixelWidth && vsize is > 0 and <= 8) w = (int)ReadUInt(vdata, vsize);
                                else if (vid == IdPixelHeight && vsize is > 0 and <= 8) h = (int)ReadUInt(vdata, vsize);
                            }
                            break;
                        case IdAudio:
                            foreach (var (aid, asize, adata) in Children(cdata, cdata + csize))
                                if (aid == IdChannels && asize is > 0 and <= 8) ch = (int)ReadUInt(adata, asize);
                            break;
                    }
                }

                if (type == 2) { _audio++; _channels.Add(ch); }
                else if (type == 1 && !_haveVideo)
                {
                    _haveVideo = true;
                    _codecId = codec;
                    _width = w;
                    _height = h;
                    // VfW: CodecPrivate is a BITMAPINFOHEADER, biCompression (FourCC) at offset 16.
                    if (codec == "V_MS/VFW/FOURCC" && privAt >= 0 && privSize >= 20)
                    {
                        var b = ReadBytes(privAt + 16, 4);
                        if (b != null)
                            _fourCC = Encoding.ASCII.GetString(b).Trim('\0', ' ');
                    }
                }
            }
        }

        // --- EBML primitives ------------------------------------------------------------
        /// <summary>Element header at <paramref name="pos"/>; size = -1 when "unknown".</summary>
        private bool ReadHeader(long pos, out uint id, out long size, out long dataStart)
        {
            id = 0; size = 0; dataStart = 0;
            if (pos < 0 || pos >= _s.Length) return false;
            _s.Position = pos;

            int first = _s.ReadByte();
            if (first <= 0) return false;
            int idLen = LeadingLength(first);
            if (idLen > 4) return false;
            id = (uint)first;
            for (int i = 1; i < idLen; i++)
            {
                int b = _s.ReadByte();
                if (b < 0) return false;
                id = (id << 8) | (uint)b;
            }

            first = _s.ReadByte();
            if (first <= 0) return false;
            int sLen = LeadingLength(first);
            if (sLen > 8) return false;
            ulong value = (ulong)(first & (0xFF >> sLen));
            bool allOnes = value == (ulong)(0xFF >> sLen);
            for (int i = 1; i < sLen; i++)
            {
                int b = _s.ReadByte();
                if (b < 0) return false;
                value = (value << 8) | (uint)b;
                if (b != 0xFF) allOnes = false;
            }
            size = allOnes ? -1 : (long)Math.Min(value, long.MaxValue);
            dataStart = _s.Position;
            return true;
        }

        /// <summary>1 + number of leading zero bits (the EBML VINT length).</summary>
        private static int LeadingLength(int b)
        {
            for (int len = 1; len <= 8; len++)
                if ((b & (0x80 >> (len - 1))) != 0) return len;
            return 9;
        }

        private IEnumerable<(uint id, long size, long data)> Children(long start, long end)
        {
            long pos = start;
            for (int guard = 0; guard < 10_000 && pos < end; guard++)
            {
                if (!ReadHeader(pos, out var id, out var size, out var data) || size < 0) yield break;
                if (data + size > end) yield break;
                yield return (id, size, data);
                pos = data + size;
            }
        }

        private byte[]? ReadBytes(long pos, int count)
        {
            var b = new byte[count];
            _s.Position = pos;
            int read = 0;
            while (read < count)
            {
                int n = _s.Read(b, read, count - read);
                if (n <= 0) return null;
                read += n;
            }
            return b;
        }

        private ulong ReadUInt(long pos, long size)
        {
            var b = ReadBytes(pos, (int)size);
            if (b == null) return 0;
            ulong v = 0;
            foreach (var x in b) v = (v << 8) | x;
            return v;
        }

        private double? ReadFloat(long pos, long size)
        {
            var b = ReadBytes(pos, (int)size);
            if (b == null) return null;
            if (BitConverter.IsLittleEndian) Array.Reverse(b);
            return size == 4 ? BitConverter.ToSingle(b, 0) : BitConverter.ToDouble(b, 0);
        }

        private string? ReadString(long pos, long size)
        {
            if (size is <= 0 or > 4096) return null;
            var b = ReadBytes(pos, (int)size);
            return b == null ? null : Encoding.UTF8.GetString(b).TrimEnd('\0');
        }
    }
}
