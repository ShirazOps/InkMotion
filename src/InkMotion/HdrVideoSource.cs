using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InkMotion;

public sealed record HdrVideoSourceInfo(int Width, int Height, double FrameRate, string FrameRateText, VideoSourceTransfer Transfer);

/// <summary>How an HDR source clip is decoded for an HDR project.</summary>
/// <param name="WorkingFloat">True for export (half-float working space); false for tone-mapped 8-bit preview.</param>
internal sealed record HdrDecodeOptions(string FFmpegPath, HdrVideoSourceInfo Source, ProjectColourSettings Settings, bool WorkingFloat);

/// <summary>Reads a video stream's transfer characteristic from FFmpeg's stream summary.</summary>
public static partial class HdrVideoProbe
{
    private static readonly ConcurrentDictionary<string, (long Length, long Ticks, string Tool, HdrVideoSourceInfo? Info)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static HdrVideoSourceInfo? Parse(string diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        foreach (string line in diagnostic.Split('\n'))
        {
            if (!line.Contains("Stream #", StringComparison.Ordinal) || !line.Contains(": Video:", StringComparison.Ordinal) ||
                line.Contains("attached pic", StringComparison.Ordinal))
            {
                continue;
            }

            Match size = SizePattern().Match(line);
            Match rate = FpsPattern().Match(line);
            if (!rate.Success) rate = TbrPattern().Match(line);
            if (!size.Success || !rate.Success ||
                !double.TryParse(rate.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) ||
                !double.IsFinite(fps) || fps is <= 0 or > 1000)
            {
                return null;
            }

            Match transferValue = ExplicitTransferPattern().Match(line);
            VideoSourceTransfer transfer = transferValue.Success
                ? ClassifyTransfer(transferValue.Groups[1].Value)
                : VideoSourceTransfer.Unknown;
            return new(int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture), fps, rate.Groups[1].Value, transfer);
        }
        return null;
    }

    /// <summary>Probes once per file version and FFmpeg executable; returns null when the file cannot be read.</summary>
    public static HdrVideoSourceInfo? Probe(string ffmpegPath, string sourcePath)
    {
        var file = new FileInfo(sourcePath);
        if (!file.Exists || !File.Exists(ffmpegPath)) return null;
        if (Cache.TryGetValue(file.FullName, out var cached) && cached.Length == file.Length &&
            cached.Ticks == file.LastWriteTimeUtc.Ticks && string.Equals(cached.Tool, ffmpegPath, StringComparison.OrdinalIgnoreCase))
        {
            return cached.Info;
        }

        HdrVideoSourceInfo? info = null;
        try
        {
            using Process process = FFmpegAudioEncoder.Start(ffmpegPath, ["-hide_banner", "-nostdin", "-i", file.FullName]);
            Task<string> errors = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                FFmpegAudioEncoder.Terminate(process);
                process.WaitForExit();
                return null;
            }
            info = Parse(errors.GetAwaiter().GetResult());
            if (info is { Transfer: VideoSourceTransfer.Unknown })
                info = info with { Transfer = ProbeTransfer(ffmpegPath, file.FullName) };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Trace.TraceWarning($"Could not probe {file.Name} for HDR: {ex.Message}");
        }
        if (info is { Transfer: not VideoSourceTransfer.Unknown })
            Cache[file.FullName] = (file.Length, file.LastWriteTimeUtc.Ticks, ffmpegPath, info);
        return info;
    }

    private static VideoSourceTransfer ProbeTransfer(string ffmpegPath, string sourcePath)
    {
        string probe = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "ffprobe.exe");
        if (!File.Exists(probe)) return VideoSourceTransfer.Unknown;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string json = FFmpegAudioEncoder.Run(probe,
                ["-v", "error", "-select_streams", "V:0", "-show_entries", "stream=color_transfer", "-of", "json", sourcePath],
                timeout.Token);
            return ParseTransfer(json);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or
            IOException or OperationCanceledException or JsonException)
        {
            Trace.TraceWarning($"Could not probe the transfer of {Path.GetFileName(sourcePath)}: {ex.Message}");
            return VideoSourceTransfer.Unknown;
        }
    }

    internal static VideoSourceTransfer ParseTransfer(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("streams", out JsonElement streams) ||
            streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0 ||
            !streams[0].TryGetProperty("color_transfer", out JsonElement value) || value.ValueKind != JsonValueKind.String)
            return VideoSourceTransfer.Unknown;
        return ClassifyTransfer(value.GetString());
    }

    private static VideoSourceTransfer ClassifyTransfer(string? value) =>
        value switch
        {
            "smpte2084" => VideoSourceTransfer.Pq,
            "arib-std-b67" => VideoSourceTransfer.Hlg,
            "bt709" or "smpte170m" or "smpte240m" or "iec61966-2-1" or "bt2020-10" or "bt2020-12" => VideoSourceTransfer.Sdr,
            null or "" or "unknown" or "unspecified" => VideoSourceTransfer.Unknown,
            _ => VideoSourceTransfer.Unsupported,
        };

    internal static (string Path, HdrDecodeOptions? Options) SelectSource(
        TimelineClipProject clip, ProjectColourSettings? colour, string? ffmpegPath, bool workingFloat)
    {
        string original = clip.SourcePath ?? string.Empty;
        if (clip.SourceTransfer == VideoSourceTransferOverride.Sdr ||
            (colour is null && clip.SourceTransfer == VideoSourceTransferOverride.Auto))
        {
            return (VideoProxy.GetRenderPath(clip), null);
        }

        if (string.IsNullOrWhiteSpace(ffmpegPath) || !Path.IsPathFullyQualified(ffmpegPath) ||
            !File.Exists(ffmpegPath))
            throw new InvalidOperationException("Choose and check a local FFmpeg executable on the Export page to determine or decode the source transfer.");
        if (string.IsNullOrWhiteSpace(original) || !File.Exists(original))
            throw new InvalidOperationException("The original video source is unavailable. Relink it before decoding its colour transfer.");

        HdrVideoSourceInfo info = Probe(ffmpegPath, original) ??
            throw new InvalidOperationException($"FFmpeg could not probe {Path.GetFileName(original)}. Check the source and FFmpeg installation.");
        return SelectProbedSource(clip, colour, ffmpegPath, info, workingFloat);
    }

    internal static (string Path, HdrDecodeOptions? Options) SelectProbedSource(
        TimelineClipProject clip, ProjectColourSettings? colour, string ffmpegPath,
        HdrVideoSourceInfo info, bool workingFloat)
    {
        string original = clip.SourcePath ?? string.Empty;
        VideoSourceTransfer transfer = clip.SourceTransfer switch
        {
            VideoSourceTransferOverride.Auto => info.Transfer,
            VideoSourceTransferOverride.Sdr => VideoSourceTransfer.Sdr,
            VideoSourceTransferOverride.Pq => VideoSourceTransfer.Pq,
            VideoSourceTransferOverride.Hlg => VideoSourceTransfer.Hlg,
            _ => throw new InvalidOperationException("The source transfer setting is invalid."),
        };
        if (transfer is VideoSourceTransfer.Unknown or VideoSourceTransfer.Unsupported)
            throw new InvalidOperationException($"The colour transfer of {Path.GetFileName(original)} is {transfer.ToString().ToLowerInvariant()}. Choose SDR, HDR10 (PQ), or HLG in the clip inspector.");
        if (transfer == VideoSourceTransfer.Sdr)
            return (VideoProxy.GetRenderPath(clip), null);

        return (original, new HdrDecodeOptions(ffmpegPath, info with { Transfer = transfer },
            colour ?? new ProjectColourSettings(), workingFloat && colour is not null));
    }

    [GeneratedRegex(@"/([a-z0-9-]+)(?:[), ]|$)")]
    private static partial Regex ExplicitTransferPattern();

    [GeneratedRegex(@", (\d{2,5})x(\d{2,5})\b")]
    private static partial Regex SizePattern();

    [GeneratedRegex(@"([\d.]+) fps\b")]
    private static partial Regex FpsPattern();

    [GeneratedRegex(@"([\d.]+) tbr\b")]
    private static partial Regex TbrPattern();
}

/// <summary>
/// Decodes PQ/HLG video through FFmpeg as 16-bit Rec.2020 RGB, then converts frames to the project working space.
/// Frames are read sequentially; backward seeks and long jumps restart the decoder at the requested time.
/// </summary>
internal sealed class FFmpegHdrFrameReader : IDisposable
{
    private readonly HdrDecodeOptions _options;
    private readonly string _sourcePath;
    private readonly byte[] _raw;
    private Process? _process;
    private Task<string>? _errors;
    private long _nextIndex;
    private long _currentIndex = -1;
    private bool _ended;
    private bool _disposed;
    private Exception? _failure;

    public FFmpegHdrFrameReader(string sourcePath, HdrDecodeOptions options)
    {
        _sourcePath = sourcePath;
        _options = options;
        Width = options.Source.Width;
        Height = options.Source.Height;
        _raw = new byte[checked(Width * Height * 6)];
        Pixels = new byte[checked(Width * Height * (options.WorkingFloat ? 8 : 4))];
    }

    public int Width { get; }
    public int Height { get; }
    /// <summary>RGBA half-float working pixels when decoding for export; otherwise tone-mapped BGRA.</summary>
    public byte[] Pixels { get; }
    public long FrameVersion { get; private set; }

    public bool TryGetFrame(double sourceSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failure is not null)
            throw new InvalidOperationException("The HDR decoder has failed and cannot be reused.", _failure);
        double fps = _options.Source.FrameRate;
        long index = Math.Max(0, (long)Math.Floor(sourceSeconds * fps + 1e-6));
        if (index == _currentIndex) return true;
        long maximumSkip = Math.Max(8, (long)Math.Ceiling(fps * 2));
        if (_ended && index >= _nextIndex) return false;
        if (_process is null || index < _nextIndex || index - _nextIndex > maximumSkip)
        {
            try
            {
                Restart(index);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _failure = ex;
                Stop();
                throw;
            }
        }

        while (_nextIndex <= index)
        {
            bool available;
            try
            {
                available = ReadRaw();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _failure = ex;
                Stop();
                throw;
            }
            if (!available)
            {
                _ended = true;
                return false;
            }
            _nextIndex++;
        }

        if (_options.WorkingFloat)
            HdrColour.DecodeToWorking(_raw, Pixels, _options.Source.Transfer, _options.Settings);
        else
            HdrColour.DecodeToPreview(_raw, Pixels, _options.Source.Transfer, _options.Settings);
        _currentIndex = _nextIndex - 1;
        FrameVersion++;
        return true;
    }

    private void Restart(long index)
    {
        Stop();
        string start = (index / _options.Source.FrameRate).ToString("0.######", CultureInfo.InvariantCulture);
        try
        {
            _process = FFmpegAudioEncoder.Start(_options.FFmpegPath,
            [
                "-hide_banner", "-loglevel", "error", "-nostdin", "-ss", start, "-i", _sourcePath,
                "-map", "0:V:0", "-an", "-sn", "-dn",
                "-vf", $"fps={_options.Source.FrameRateText},scale=in_color_matrix=bt2020:out_color_matrix=bt2020,format=rgb48le",
                "-f", "rawvideo", "pipe:1",
            ]);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Could not start FFmpeg for {Path.GetFileName(_sourcePath)}: {ex.Message}", ex);
        }
        _errors = FFmpegAudioEncoder.ReadTailAsync(_process.StandardError);
        _nextIndex = index;
        _ended = false;
    }

    private bool ReadRaw()
    {
        Stream output = _process!.StandardOutput.BaseStream;
        int filled = ReadFrameBytes(output, _raw);
        if (filled == _raw.Length) return true;
        if (!_process.WaitForExit(2000))
            throw new IOException($"FFmpeg did not finish decoding {Path.GetFileName(_sourcePath)}.");
        string diagnostic = _errors?.GetAwaiter().GetResult() ?? string.Empty;
        ValidateEndOfStream(filled, _raw.Length, _process.ExitCode, _sourcePath, diagnostic);
        return false;
    }

    internal static int ReadFrameBytes(Stream output, byte[] raw)
    {
        int filled = 0;
        while (filled < raw.Length)
        {
            int read = output.Read(raw, filled, raw.Length - filled);
            if (read == 0) break;
            filled += read;
        }
        return filled;
    }

    internal static void ValidateEndOfStream(int filled, int frameBytes, int exitCode, string sourcePath, string diagnostic)
    {
        if (filled != 0 || exitCode != 0)
            throw new IOException($"FFmpeg HDR decode failed for {Path.GetFileName(sourcePath)} (exit {exitCode}, {filled}/{frameBytes} frame bytes): {diagnostic}");
    }

    private void Stop()
    {
        if (_process is null) return;
        FFmpegAudioEncoder.Terminate(_process);
        _process.WaitForExit();
        _process.Dispose();
        _process = null;
        _errors = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
