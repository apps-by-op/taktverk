using System.Buffers.Binary;

namespace Taktverk.Core.Audio;

/// <summary>Decoded audio: one float array per channel, full scale = ±1.0.</summary>
public sealed record AudioData(
    string FileName,
    int SampleRate,
    int BitDepth,
    string Encoding,
    long FileFrames,
    long StartFrame,
    float[][] Samples)
{
    public int Channels => Samples.Length;
    public int Frames => Samples[0].Length;
    public double DurationSeconds => (double)Frames / SampleRate;
    public double StartSeconds => (double)StartFrame / SampleRate;
}

/// <summary>Reads uncompressed RIFF/WAVE files (PCM 8/16/24/32 bit, IEEE float 32/64 bit) without external tools.</summary>
public static class WavFile
{
    /// <summary>Longest passage decoded in one call. Longer files need startSeconds and durationSeconds.</summary>
    public const double MaxSeconds = 300;

    public static AudioData Read(string path, double? startSeconds = null, double? durationSeconds = null)
    {
        try
        {
            return ReadCore(path, startSeconds, durationSeconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TaktverkException(ErrorCodes.InvalidArgument,
                $"'{Path.GetFileName(path)}' could not be read: the file is truncated, in use or not accessible ({ex.GetType().Name}).");
        }
    }

    private static AudioData ReadCore(string path, double? startSeconds, double? durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new TaktverkException(ErrorCodes.InvalidArgument, "A file path is required.");
        var name = Path.GetFileName(path);
        if (!File.Exists(path))
            throw new TaktverkException(ErrorCodes.InvalidArgument, $"Audio file '{name}' was not found. Give an absolute path to a local WAV file.");
        if (startSeconds is < 0 || durationSeconds is <= 0)
            throw new TaktverkException(ErrorCodes.InvalidArgument, "startSeconds must be 0 or more and durationSeconds must be positive.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var header = new byte[12];
        if (stream.Read(header) < 12 || !Tag(header, 0, "RIFF") || !Tag(header, 8, "WAVE"))
        {
            var hint = Tag(header, 0, "RF64") ? "RF64 files are not supported." : "It is not a RIFF/WAVE file.";
            throw new TaktverkException(ErrorCodes.Unsupported, $"'{name}' cannot be read. {hint} Export as WAV.");
        }

        int format = 0, channels = 0, sampleRate = 0, blockAlign = 0, bits = 0;
        long dataStart = -1, dataLength = 0;
        var chunk = new byte[8];
        while (stream.Read(chunk) == 8)
        {
            long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4));
            if (Tag(chunk, 0, "fmt "))
            {
                if (size < 16) throw new TaktverkException(ErrorCodes.Unsupported, $"'{name}' has a damaged format chunk.");
                var fmt = new byte[Math.Min(size, 40)];
                stream.ReadExactly(fmt);
                format = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt.AsSpan(4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(12));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14));
                if (format == 0xFFFE && fmt.Length >= 26) format = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(24));
                stream.Seek(size - fmt.Length + (size & 1), SeekOrigin.Current);
            }
            else if (Tag(chunk, 0, "data"))
            {
                dataStart = stream.Position;
                var rest = stream.Length - dataStart;
                dataLength = size == 0 || size == uint.MaxValue || size > rest ? rest : size;
                break;
            }
            else
            {
                stream.Seek(size + (size & 1), SeekOrigin.Current);
            }
        }

        var encoding = format switch { 1 => "pcm", 3 => "float", _ => "" };
        var supported = (format == 1 && bits is 8 or 16 or 24 or 32) || (format == 3 && bits is 32 or 64);
        if (dataStart < 0 || channels < 1 || sampleRate < 1 || blockAlign < 1)
            throw new TaktverkException(ErrorCodes.Unsupported, $"'{name}' has no readable format or data chunk.");
        if (!supported || blockAlign != channels * bits / 8)
            throw new TaktverkException(ErrorCodes.Unsupported,
                $"'{name}' uses an unsupported encoding (format tag {format}, {bits} bit). Supported: PCM 8/16/24/32 bit and float 32/64 bit.");

        var fileFrames = dataLength / blockAlign;
        var start = Math.Min((long)Math.Round((startSeconds ?? 0) * sampleRate), fileFrames);
        var frames = fileFrames - start;
        if (durationSeconds is { } d) frames = Math.Min(frames, (long)Math.Round(d * sampleRate));
        if (frames <= 0)
            throw new TaktverkException(ErrorCodes.InvalidArgument, $"'{name}' has no audio in the requested range (file length {(double)fileFrames / sampleRate:0.###} s).");
        if (frames > MaxSeconds * sampleRate)
            throw new TaktverkException(ErrorCodes.InvalidArgument,
                $"The requested passage of '{name}' is {(double)frames / sampleRate:0.#} s. At most {MaxSeconds:0} s is analysed per call; use startSeconds and durationSeconds.");

        var samples = new float[channels][];
        for (var c = 0; c < channels; c++) samples[c] = new float[frames];
        stream.Seek(dataStart + start * blockAlign, SeekOrigin.Begin);
        var buffer = new byte[blockAlign * 16384];
        var bytesPerSample = bits / 8;
        long frame = 0;
        while (frame < frames)
        {
            var want = (int)Math.Min(buffer.Length, (frames - frame) * blockAlign);
            stream.ReadExactly(buffer, 0, want);
            for (var offset = 0; offset < want; offset += blockAlign, frame++)
                for (var c = 0; c < channels; c++)
                    samples[c][frame] = Decode(buffer.AsSpan(offset + c * bytesPerSample, bytesPerSample), format, bits);
        }
        return new AudioData(name, sampleRate, bits, encoding, fileFrames, start, samples);
    }

    /// <summary>Writes a WAV file: 16 or 24 bit PCM, or 32 bit float.</summary>
    public static void Write(string path, int sampleRate, float[][] samples, int bitDepth = 24)
    {
        if (bitDepth is not (16 or 24 or 32)) throw new ArgumentOutOfRangeException(nameof(bitDepth));
        int channels = samples.Length, frames = samples[0].Length, bytes = bitDepth / 8;
        var data = new byte[frames * channels * bytes];
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < channels; c++)
            {
                var span = data.AsSpan((i * channels + c) * bytes, bytes);
                var x = samples[c][i];
                if (bitDepth == 32) BinaryPrimitives.WriteSingleLittleEndian(span, x);
                else
                {
                    var full = bitDepth == 16 ? 32768.0 : 8388608.0;
                    var v = (int)Math.Clamp(Math.Round(x * full), -full, full - 1);
                    span[0] = (byte)v; span[1] = (byte)(v >> 8);
                    if (bitDepth == 24) span[2] = (byte)(v >> 16);
                }
            }
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8); writer.Write(36 + data.Length); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16);
        writer.Write((ushort)(bitDepth == 32 ? 3 : 1)); writer.Write((ushort)channels);
        writer.Write(sampleRate); writer.Write(sampleRate * channels * bytes);
        writer.Write((ushort)(channels * bytes)); writer.Write((ushort)bitDepth);
        writer.Write("data"u8); writer.Write(data.Length); writer.Write(data);
    }

    private static bool Tag(byte[] bytes, int offset, string tag) =>
        bytes.Length >= offset + 4 && bytes[offset] == tag[0] && bytes[offset + 1] == tag[1] && bytes[offset + 2] == tag[2] && bytes[offset + 3] == tag[3];

    private static float Decode(ReadOnlySpan<byte> s, int format, int bits) => (format, bits) switch
    {
        (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(s),
        (3, 64) => (float)BinaryPrimitives.ReadDoubleLittleEndian(s),
        (1, 8) => (s[0] - 128) / 128f,
        (1, 16) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
        (1, 24) => ((s[0] | (s[1] << 8) | ((sbyte)s[2] << 16))) / 8388608f,
        _ => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
    };
}
