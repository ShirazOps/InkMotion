using System.Diagnostics;
using System.Text.Json;
using NAudio.Wave;
using Xunit;

namespace InkMotion.Tests;

public sealed class FFmpegFactAttribute : FactAttribute
{
    public FFmpegFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")))
            Skip = "Optional integration test: set INKMOTION_TEST_FFMPEG to a local FFmpeg executable.";
    }
}

public sealed class FFmpegExportTests
{
    [FFmpegFact]
    public void OpticalFlowProxyPreservesDurationAndGeneratesIntermediateMotion()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-optical-flow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "source.mp4");
        string repeated = Path.Combine(directory, "repeated.mp4");
        string opticalPixels = Path.Combine(directory, "optical.gray");
        string repeatedPixels = Path.Combine(directory, "repeated.gray");
        try
        {
            FFmpegAudioEncoder.Run(ffmpeg,
                ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi",
                    "-i", "testsrc2=size=96x64:rate=12:duration=2", "-an",
                    "-c:v", "libx264", "-crf", "16", "-preset", "fast",
                    "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "smpte170m", source], CancellationToken.None);
            VideoProxyResult proxy = VideoOpticalFlowProxy.Generate(source, 2, 12, ffmpeg, directory);
            FFmpegAudioEncoder.Run(ffmpeg,
                ["-hide_banner", "-loglevel", "error", "-y", "-i", source,
                    "-vf", "fps=48", "-an", "-c:v", "libx264", "-crf", "16", "-preset", "fast",
                    "-pix_fmt", "yuv420p", repeated], CancellationToken.None);
            foreach ((string input, string output) in new[] { (proxy.Path, opticalPixels), (repeated, repeatedPixels) })
            {
                FFmpegAudioEncoder.Run(ffmpeg,
                    ["-hide_banner", "-loglevel", "error", "-y", "-i", input,
                        "-pix_fmt", "gray", "-f", "rawvideo", output], CancellationToken.None);
            }

            byte[] optical = File.ReadAllBytes(opticalPixels);
            byte[] baseline = File.ReadAllBytes(repeatedPixels);
            const int frameBytes = 96 * 64;
            Assert.Equal(96 * frameBytes, optical.Length);
            Assert.Equal(optical.Length, baseline.Length);
            double difference = Enumerable.Range(frameBytes * 14, frameBytes)
                .Average(index => Math.Abs(optical[index] - baseline[index]));
            Assert.True(difference > 1, $"Interpolated motion differs too little from frame repetition: {difference:F2}.");
            Assert.Equal(new FileInfo(source).Length, proxy.SourceLength);
            var clip = new TimelineClipProject
            {
                SourcePath = source,
                ProxyPath = proxy.Path,
                UseProxy = true,
                ProxySourceLength = proxy.SourceLength,
                ProxySourceLastWriteUtcTicks = proxy.SourceLastWriteUtcTicks,
            };
            Assert.Equal(proxy.Path, VideoProxy.GetRenderPath(clip));
            Assert.Equal(source, VideoTimelineEditing.CreatePreviewAudioProject(
                new TimelineClipLocation(new TimelineTrackProject { Kind = TimelineTrackKind.Video }, clip),
                originalPreview: false, hasSoloAudio: false).AudioPath);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void OpticalFlowProxyRejectsInvalidSourceBeforeStartingFfmpeg()
    {
        Assert.Throws<FileNotFoundException>(() => VideoOpticalFlowProxy.Generate(
            Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.mp4"),
            1, 24, @"C:\missing-ffmpeg.exe", Path.GetTempPath()));
    }

    [FFmpegFact]
    public void OpticalFlowProxyHonoursCancellationWithoutCreatingAProxy()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-optical-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "source.mp4");
        try
        {
            File.WriteAllBytes(source, [0]);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                VideoOpticalFlowProxy.Generate(source, 1, 24, ffmpeg, directory, cancellation.Token));
            Assert.Equal(new[] { source }, Directory.GetFiles(directory));
        }
        finally
        {
            File.Delete(source);
            Directory.Delete(directory);
        }
    }

    [FFmpegFact]
    public void OpticalFlowProxyRejectsHdrInsteadOfCreatingAnSdrCopy()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-optical-hdr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "source.mp4");
        try
        {
            FFmpegAudioEncoder.Run(ffmpeg,
                ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi",
                    "-i", "testsrc2=size=96x64:rate=12:duration=1", "-an",
                    "-c:v", "libx264", "-x264-params",
                    "colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc", source], CancellationToken.None);
            Assert.Throws<NotSupportedException>(() =>
                VideoOpticalFlowProxy.Generate(source, 1, 12, ffmpeg, directory));
            Assert.Equal(new[] { source }, Directory.GetFiles(directory));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void Hdr10PlusMetadataRequiresAConsecutiveEntryForEveryOutputFrame()
    {
        string path = Path.Combine(Path.GetTempPath(), $"inkmotion-hdr10plus-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {"JSONInfo":{"HDR10plusProfile":"A"},"padding":"{{padding}}","SceneInfo":[
                {"SequenceFrameIndex":0},{"SequenceFrameIndex":1},{"SequenceFrameIndex":2}]}
                """.Replace("{{padding}}", new string('x', 70_000), StringComparison.Ordinal));

            Hdr10PlusMetadata.Validate(path, 3);

            File.WriteAllText(path, """
                {"SceneInfo":[{"SequenceFrameIndex":0},{"SequenceFrameIndex":2},{"SequenceFrameIndex":3}]}
                """);
            Assert.Throws<InvalidDataException>(() => Hdr10PlusMetadata.Validate(path, 3));

            File.WriteAllText(path, """{"SceneInfo":[{"SequenceFrameIndex":0},{"SequenceFrameIndex":1}]}""");
            Assert.Throws<InvalidDataException>(() => Hdr10PlusMetadata.Validate(path, 3));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Hdr10PlusMetadataIsPassedToSoftwareX265ByLocalFileName()
    {
        var request = new VideoExportRequest(new EditorProject { Colour = new(ProjectColourSpace.Hdr10Pq) },
            VideoExportProfile.Create(ExportResolution.P720, 30), VideoExportCodec.Hevc, "out.mp4", 720,
            FFmpeg: new(@"C:\ffmpeg.exe", FFmpegVideoEncoder.Software, FFmpegVideoContainer.Mp4,
                FFmpegVideoAudioCodec.Aac));

        IReadOnlyList<string> arguments = FFmpegVideoExporter.BuildSegmentArguments(
            request, "segment.mp4", "metadata.json");
        int parametersIndex = Array.IndexOf(arguments.ToArray(), "-x265-params");

        Assert.True(parametersIndex >= 0);
        Assert.Contains("dhdr10-info=metadata.json", arguments[parametersIndex + 1]);
        Assert.DoesNotContain(@"C:\metadata.json", arguments[parametersIndex + 1]);
    }

    [Fact]
    public void Hdr10PlusMetadataIsRestrictedToPqSoftwareHevc()
    {
        string path = Path.Combine(Path.GetTempPath(), $"inkmotion-hdr10plus-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"SceneInfo":[]}""");
        try
        {
            var profile = VideoExportProfile.Create(ExportResolution.P720, 30);
            var settings = new FFmpegVideoSettings(@"C:\ffmpeg.exe", FFmpegVideoEncoder.Software,
                FFmpegVideoContainer.Mp4, FFmpegVideoAudioCodec.Aac, Hdr10PlusMetadataPath: path);
            var request = new VideoExportRequest(new EditorProject { Colour = new(ProjectColourSpace.Hdr10Pq) },
                profile, VideoExportCodec.Hevc, "out.mp4", 720, FFmpeg: settings);

            FFmpegVideoExporter.ValidateColour(request);
            Assert.Throws<ArgumentException>(() => FFmpegVideoExporter.ValidateColour(
                request with { Project = new EditorProject() }));
            Assert.Throws<ArgumentException>(() => FFmpegVideoExporter.ValidateColour(
                request with { FFmpeg = settings with { Encoder = FFmpegVideoEncoder.Nvidia } }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AutomaticHdr10PlusUsesMeasuredLightLevelsAndExcludesSuppliedMetadata()
    {
        var settings = new FFmpegVideoSettings(@"C:\ffmpeg.exe", FFmpegVideoEncoder.Software,
            FFmpegVideoContainer.Mp4, FFmpegVideoAudioCodec.Aac, GenerateHdr10Plus: true);
        var request = new VideoExportRequest(new EditorProject { Colour = new(ProjectColourSpace.Hdr10Pq) },
            VideoExportProfile.Create(ExportResolution.P720, 30), VideoExportCodec.Hevc, "out.mp4", 720,
            FFmpeg: settings);

        FFmpegVideoExporter.ValidateColour(request);
        string parameters = string.Join(' ', FFmpegVideoExporter.BuildSegmentArguments(
            request, "segment.mp4", "hdr10plus-0000000000.json", new Hdr10LightLevel(812, 97)));
        Assert.Contains("max-cll=812,97", parameters);
        Assert.Contains("dhdr10-info=hdr10plus-0000000000.json", parameters);
        Assert.Throws<ArgumentException>(() => FFmpegVideoExporter.ValidateColour(
            request with { FFmpeg = settings with { Hdr10PlusMetadataPath = "supplied.json" } }));
        Assert.Throws<ArgumentException>(() => FFmpegVideoExporter.ValidateColour(
            request with { Project = new EditorProject { Colour = new(ProjectColourSpace.Hlg) } }));
        Assert.Throws<ArgumentException>(() => FFmpegVideoExporter.ValidateColour(
            request with { FFmpeg = settings with { Encoder = FFmpegVideoEncoder.Nvidia } }));
        Assert.Throws<ArgumentException>(() => FFmpegVideoExporter.ValidateColour(
            request with { Codec = VideoExportCodec.Av1 }));
    }

    [Fact]
    public void WindowsMediaAndAv1_ValidateExplicitContainersAndBackends()
    {
        var wmv = new FFmpegVideoSettings(@"C:\ffmpeg.exe", FFmpegVideoEncoder.Software,
            FFmpegVideoContainer.Asf, FFmpegVideoAudioCodec.Wma);
        wmv.Validate(48000);
        wmv.ValidateCodec(VideoExportCodec.Wmv);
        Assert.Equal(".wmv", wmv.Extension);
        Assert.Equal("wmv2", wmv.EncoderName(VideoExportCodec.Wmv));
        Assert.Throws<ArgumentException>(() => wmv.ValidateCodec(VideoExportCodec.Av1));
        Assert.Throws<ArgumentException>(() => (wmv with { Encoder = FFmpegVideoEncoder.Nvidia }).ValidateCodec(VideoExportCodec.Wmv));
        Assert.Throws<ArgumentException>(() => (wmv with { AudioCodec = FFmpegVideoAudioCodec.Aac }).Validate(48000));
        Assert.Throws<ArgumentException>(() => wmv.Validate(96000));
        Assert.Throws<ArgumentException>(() => new AudioExportSettings(AudioExportCodec.Wma, 48000).Validate());
        Assert.Equal(".wma", new AudioExportSettings(AudioExportCodec.Wma, 48000).Extension);
        foreach (FFmpegVideoContainer container in new[] { FFmpegVideoContainer.Mp4, FFmpegVideoContainer.Matroska })
        {
            var av1 = wmv with { Container = container, AudioCodec = FFmpegVideoAudioCodec.Aac };
            av1.Validate(48000);
            av1.ValidateCodec(VideoExportCodec.Av1);
            Assert.Equal("libaom-av1", av1.EncoderName(VideoExportCodec.Av1));
            Assert.Equal("av1_nvenc", (av1 with { Encoder = FFmpegVideoEncoder.Nvidia }).EncoderName(VideoExportCodec.Av1));
            Assert.Equal("av1_qsv", (av1 with { Encoder = FFmpegVideoEncoder.Intel }).EncoderName(VideoExportCodec.Av1));
            Assert.Equal("av1_amf", (av1 with { Encoder = FFmpegVideoEncoder.Amd }).EncoderName(VideoExportCodec.Av1));
        }
        Assert.Throws<NotSupportedException>(() => VideoExporter.Export(new(new(),
            VideoExportProfile.Create(ExportResolution.P720, 30), VideoExportCodec.Av1,
            "must-not-be-created.mp4", 720), null, CancellationToken.None));
        Assert.False(FFmpegMediaImport.CanPrepare("image.png"));
        Assert.True(FFmpegMediaImport.CanPrepare("VIDEO.WMV"));
        Assert.True(FFmpegMediaImport.CanPrepare("video.mp4"));
    }

    [FFmpegFact]
    public void Wma_ExportsAndImportsRetainedNativeEditingCopy()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-wma-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string input = Path.Combine(directory, "tone.wav");
            WriteTone(input, 0.6);
            var project = new EditorProject { AudioTracks = [new() { AudioPath = input }] };
            foreach (int rate in new[] { 44100, 48000 })
            {
                string output = Path.Combine(directory, $"tone-{rate}.wma");
                AudioExporter.Export(project, new(AudioExportCodec.Wma, rate, FFmpegPath: ffmpeg),
                    output, null, CancellationToken.None);
                using JsonDocument probe = Probe(ffmpeg, output);
                Assert.Equal("wmav2", probe.RootElement.GetProperty("streams")[0].GetProperty("codec_name").GetString());
                Assert.Equal(rate.ToString(), probe.RootElement.GetProperty("streams")[0].GetProperty("sample_rate").GetString());
                byte[] original = File.ReadAllBytes(output);
                string prepared = FFmpegMediaImport.Prepare(output, ffmpeg, directory, CancellationToken.None);
                Assert.Equal(".wav", Path.GetExtension(prepared));
                Assert.Equal(original, File.ReadAllBytes(output));
                Assert.Equal(prepared, FFmpegMediaImport.Prepare(output, ffmpeg, directory, CancellationToken.None));
                using var reader = new AudioFileReader(prepared);
                Assert.Equal(2, reader.WaveFormat.Channels);
                Assert.Equal(rate, reader.WaveFormat.SampleRate);
                Assert.InRange(reader.TotalTime.TotalSeconds, 0.55, 0.75);
                float[] samples = new float[reader.WaveFormat.SampleRate / 4 * 2];
                Assert.True(reader.Read(samples, 0, samples.Length) > 0);
                Assert.InRange(samples.Max(Math.Abs), 0.1f, 0.5f);
            }
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                FFmpegMediaImport.Prepare(Path.Combine(directory, "tone-48000.wma"), ffmpeg, directory, cancellation.Token));
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [FFmpegFact]
    public void WmvAndAv1_ExportRealCodecsImportNativeFramesAndReExport()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-modern-formats-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string input = Path.Combine(directory, "tone.wav");
            WriteTone(input, 0.6);
            var project = new EditorProject
            {
                FrameRate = 30, AudioTracks = [new() { AudioPath = input }],
                Frames = [new() { IsKeyframe = true, ExposureFrames = 18,
                    Strokes = [InkStrokeEditing.CreateShape(InkShape.Rectangle, 0, 0, 1, 1, 4, 0xFFFF0000, true)] }],
            };
            foreach (FFmpegVideoContainer container in Enum.GetValues<FFmpegVideoContainer>())
            {
                bool wmv = container == FFmpegVideoContainer.Asf;
                WriteTone(input, wmv ? 5.3 : 0.6);
                project.Frames[0].ExposureFrames = wmv ? 159 : 18;
                var settings = new FFmpegVideoSettings(ffmpeg, FFmpegVideoEncoder.Software, container,
                    wmv ? FFmpegVideoAudioCodec.Wma : FFmpegVideoAudioCodec.Aac);
                string output = Path.Combine(directory, $"movie-{container}{settings.Extension}");
                VideoExportResult result = VideoExporter.Export(new(project,
                    VideoExportProfile.Create(ExportResolution.P720, 30),
                    wmv ? VideoExportCodec.Wmv : VideoExportCodec.Av1, output, 720, FFmpeg: settings), null, CancellationToken.None);
                Assert.Equal(wmv ? "wmv2" : "libaom-av1", result.EncoderName);
                Assert.Equal(wmv ? 159 : 18, result.FrameCount);
                using JsonDocument probe = Probe(ffmpeg, output);
                JsonElement[] streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
                Assert.Contains(streams, stream => stream.GetProperty("codec_name").GetString() == (wmv ? "wmv2" : "av1"));
                Assert.Contains(streams, stream => stream.GetProperty("codec_name").GetString() == (wmv ? "wmav2" : "aac"));
                Run(ffmpeg, "-v", "error", "-xerror", "-i", output, "-f", "null", "-");
                string prepared = FFmpegMediaImport.Prepare(output, ffmpeg, directory, CancellationToken.None);
                Assert.NotEqual(output, prepared);
                using (var reader = new MediaFoundationVideoReader(prepared))
                {
                    Assert.True(reader.TryGetFrame(0.25));
                    Assert.Equal((1280, 720), (reader.Width, reader.Height));
                    int centre = (360 * reader.Width + 640) * 4;
                    Assert.InRange(reader.Pixels[centre + 2], 220, 255);
                    Assert.InRange(reader.Pixels[centre + 1], 0, 25);
                    Assert.InRange(reader.Pixels[centre], 0, 25);
                    if (wmv)
                    {
                        Assert.True(reader.TryGetFrame(5.2));
                        Assert.InRange(reader.Pixels[centre + 2], 220, 255);
                    }
                }
                using (var reader = new MediaFoundationReader(prepared))
                {
                    Assert.InRange(reader.TotalTime.TotalSeconds, wmv ? 5.25 : 0.55, wmv ? 5.5 : 0.8);
                    byte[] samples = new byte[48000];
                    Assert.True(reader.Read(samples, 0, samples.Length) > 0);
                    Assert.Contains(samples, value => value != 0);
                }
                var imported = new EditorProject { VideoTracks = [new() { Kind = TimelineTrackKind.Video,
                    Clips = [new() { SourcePath = prepared, SourceDurationSeconds = 0.6, SourceOutSeconds = 0.6 }] }] };
                string reexport = Path.Combine(directory, $"roundtrip-{container}.mp4");
                VideoExporter.Export(new(imported, VideoExportProfile.Create(ExportResolution.P720, 30),
                    VideoExportCodec.H264, reexport, 720), null, CancellationToken.None);
                using var decoded = new MediaFoundationVideoReader(reexport);
                Assert.True(decoded.TryGetFrame(0.25));
                Assert.InRange(decoded.Pixels[(360 * decoded.Width + 640) * 4 + 2], 220, 255);
                Assert.Equal(prepared, FFmpegMediaImport.Prepare(prepared, ffmpeg, directory, CancellationToken.None));
            }
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [FFmpegHardwareFact]
    public void ConfiguredHardware_RoundTripsCompositedVideoAt1080And4K60()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string[] configured = Environment.GetEnvironmentVariable("INKMOTION_TEST_HARDWARE_ENCODERS")!
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(configured);
        var encoders = configured.Select(name => Enum.Parse<FFmpegVideoEncoder>(name, ignoreCase: true)).ToArray();
        Assert.All(encoders, encoder => Assert.True(encoder is FFmpegVideoEncoder.Nvidia or
            FFmpegVideoEncoder.Intel or FFmpegVideoEncoder.Amd, "Configure physical encoders, not Software."));
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-hardware-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var project = new EditorProject
            {
                FrameRate = 30,
                Frames = [new()
                {
                    IsKeyframe = true, ExposureFrames = 60,
                    Strokes = [InkStrokeEditing.CreateShape(InkShape.Rectangle, 0, 0, 1, 1, 4, 0xFFFF0000, true)],
                }],
            };
            foreach (FFmpegVideoEncoder encoder in encoders)
            foreach (VideoExportCodec codec in new[] { VideoExportCodec.H264, VideoExportCodec.Hevc })
            foreach (ExportResolution resolution in new[] { ExportResolution.P1080, ExportResolution.Uhd4K })
            {
                var profile = VideoExportProfile.Create(resolution, 60);
                var settings = new FFmpegVideoSettings(ffmpeg, encoder, FFmpegVideoContainer.Mp4,
                    FFmpegVideoAudioCodec.Aac);
                string output = Path.Combine(directory, $"{encoder}-{codec}-{resolution}.mp4");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                VideoExportResult result = VideoExporter.Export(new(project, profile, codec, output, 720,
                    FFmpeg: settings), null, timeout.Token);
                Assert.Equal(settings.EncoderName(codec), result.EncoderName);
                Assert.Equal(120, result.FrameCount);
                using JsonDocument probe = Probe(ffmpeg, output);
                JsonElement video = probe.RootElement.GetProperty("streams").EnumerateArray()
                    .Single(stream => stream.GetProperty("codec_type").GetString() == "video");
                Assert.Equal(codec == VideoExportCodec.H264 ? "h264" : "hevc", video.GetProperty("codec_name").GetString());
                Assert.Equal(profile.Width, video.GetProperty("width").GetInt32());
                Assert.Equal(profile.Height, video.GetProperty("height").GetInt32());
                Assert.Equal("60/1", video.GetProperty("avg_frame_rate").GetString());
                Assert.Equal("120", video.GetProperty("nb_frames").GetString());
                Assert.InRange(double.Parse(probe.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
                    System.Globalization.CultureInfo.InvariantCulture), 1.99, 2.01);
                string decoded = Path.Combine(directory, "decoded.bgra");
                Run(ffmpeg, "-y", "-v", "error", "-i", output, "-frames:v", "1",
                    "-vf", "scale=16:16", "-pix_fmt", "bgra", "-f", "rawvideo", decoded);
                byte[] pixels = File.ReadAllBytes(decoded);
                Assert.Equal(16 * 16 * 4, pixels.Length);
                int centre = (8 * 16 + 8) * 4;
                Assert.InRange(pixels[centre + 2], 220, 255);
                Assert.InRange(pixels[centre + 1], 0, 25);
                Assert.InRange(pixels[centre], 0, 25);
                Run(ffmpeg, "-v", "error", "-xerror", "-i", output, "-f", "null", "-");
            }
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void Settings_RejectIncompatibleFormatsAndMissingBackend()
    {
        Assert.Throws<ArgumentException>(() => new AudioExportSettings(AudioExportCodec.Flac, 48000).Validate());
        Assert.Throws<ArgumentException>(() => new AudioExportSettings(AudioExportCodec.Opus, 44100,
            FFmpegPath: @"C:\ffmpeg.exe").Validate());
        Assert.Throws<ArgumentException>(() => new AudioExportSettings(AudioExportCodec.Flac, 96000, 32,
            FFmpegPath: @"C:\ffmpeg.exe").Validate());
        var settings = new FFmpegVideoSettings(@"C:\ffmpeg.exe", FFmpegVideoEncoder.Nvidia,
            FFmpegVideoContainer.Mp4, FFmpegVideoAudioCodec.Flac);
        Assert.Throws<ArgumentException>(() => settings.Validate(48000));
        (settings with { Container = FFmpegVideoContainer.Matroska }).Validate(384000);
        Assert.Equal("h264_nvenc", settings.EncoderName(VideoExportCodec.H264));
        Assert.Equal("hevc_qsv", (settings with { Encoder = FFmpegVideoEncoder.Intel }).EncoderName(VideoExportCodec.Hevc));
    }

    public sealed class FFmpegHardwareFactAttribute : FactAttribute
    {
        public FFmpegHardwareFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INKMOTION_TEST_HARDWARE_ENCODERS")))
                Skip = "Optional physical-GPU test: set INKMOTION_TEST_FFMPEG and INKMOTION_TEST_HARDWARE_ENCODERS (Nvidia,Intel,Amd).";
        }
    }

    [FFmpegFact]
    public void AudioFormats_RoundTripSelectedDepthRateChannelsAndDuration()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-ffmpeg-audio-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string input = Path.Combine(directory, "tone.wav");
        try
        {
            WriteTone(input, 0.2);
            var project = new EditorProject { AudioTracks = [new() { AudioPath = input }] };
            foreach (int rate in AudioExportSettings.SampleRates)
            foreach (int depth in new[] { 16, 24 })
            {
                string output = Path.Combine(directory, $"audio-{rate}-{depth}.flac");
                AudioExportResult result = AudioExporter.Export(project,
                    new(AudioExportCodec.Flac, rate, depth, FFmpegPath: ffmpeg), output, null, CancellationToken.None);
                using JsonDocument probe = Probe(ffmpeg, output);
                JsonElement audio = probe.RootElement.GetProperty("streams")[0];
                Assert.Equal("flac", audio.GetProperty("codec_name").GetString());
                Assert.Equal(rate.ToString(), audio.GetProperty("sample_rate").GetString());
                Assert.Equal(depth.ToString(), audio.GetProperty("bits_per_raw_sample").GetString());
                Assert.Equal(2, audio.GetProperty("channels").GetInt32());
                Assert.Equal(2, result.Channels);
                string decoded = Path.Combine(directory, "decoded.f32");
                Run(ffmpeg, "-y", "-v", "error", "-i", output, "-f", "f32le", decoded);
                byte[] bytes = File.ReadAllBytes(decoded);
                Assert.InRange(bytes.Length / (double)(sizeof(float) * rate * 2), 0.199, 0.201);
                float[] samples = new float[bytes.Length / sizeof(float)];
                Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
                Assert.InRange(samples.Max(Math.Abs), 0.1f, 0.4f);
                File.Delete(decoded);
            }
            string opus = Path.Combine(directory, "audio.opus");
            AudioExporter.Export(project, new(AudioExportCodec.Opus, 48000, FFmpegPath: ffmpeg),
                opus, null, CancellationToken.None);
            using JsonDocument opusProbe = Probe(ffmpeg, opus);
            Assert.Equal("opus", opusProbe.RootElement.GetProperty("streams")[0].GetProperty("codec_name").GetString());
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [FFmpegFact]
    public void HardwareChoices_UseRequestedEncoderOrFailWithoutFallback()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        foreach (FFmpegVideoEncoder encoder in new[] { FFmpegVideoEncoder.Nvidia, FFmpegVideoEncoder.Intel, FFmpegVideoEncoder.Amd })
        {
            var settings = new FFmpegVideoSettings(ffmpeg, encoder, FFmpegVideoContainer.Mp4, FFmpegVideoAudioCodec.Aac);
            var request = new VideoExportRequest(new(), VideoExportProfile.Create(ExportResolution.Uhd4K, 120),
                VideoExportCodec.H264, "", 720, FFmpeg: settings);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                Assert.Equal(settings.EncoderName(request.Codec), FFmpegVideoExporter.Probe(request, timeout.Token));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                Assert.Contains(settings.EncoderName(request.Codec), ex.Message);
            }
        }
    }

    [FFmpegFact]
    public void VideoContainers_RoundTripTheirAdvertisedAudioCodecs()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-ffmpeg-containers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string input = Path.Combine(directory, "tone.wav");
        try
        {
            WriteTone(input, 0.2);
            var project = new EditorProject { AudioTracks = [new() { AudioPath = input }] };
            foreach (FFmpegVideoContainer container in Enum.GetValues<FFmpegVideoContainer>())
            foreach (FFmpegVideoAudioCodec codec in Enum.GetValues<FFmpegVideoAudioCodec>())
            {
                if (container == FFmpegVideoContainer.Mp4 && codec != FFmpegVideoAudioCodec.Aac) continue;
                if (container == FFmpegVideoContainer.Asf || codec == FFmpegVideoAudioCodec.Wma) continue;
                var settings = new FFmpegVideoSettings(ffmpeg, FFmpegVideoEncoder.Software, container, codec);
                string output = Path.Combine(directory, $"{container}-{codec}{settings.Extension}");
                int rate = codec == FFmpegVideoAudioCodec.Pcm ? 384000 : 48000;
                VideoExportResult result = VideoExporter.Export(new(project,
                    VideoExportProfile.Create(ExportResolution.P720, 120), VideoExportCodec.H264, output, 720,
                    AudioSampleRate: rate, FFmpeg: settings), null, CancellationToken.None);
                using JsonDocument probe = Probe(ffmpeg, output);
                JsonElement audio = probe.RootElement.GetProperty("streams").EnumerateArray()
                    .Single(stream => stream.GetProperty("codec_type").GetString() == "audio");
                Assert.Equal(codec switch { FFmpegVideoAudioCodec.Pcm => "pcm_s24le",
                    FFmpegVideoAudioCodec.Flac => "flac", FFmpegVideoAudioCodec.Opus => "opus", _ => "aac" },
                    audio.GetProperty("codec_name").GetString());
                Assert.Equal(rate.ToString(), audio.GetProperty("sample_rate").GetString());
                Assert.Equal(24, result.FrameCount);
            }
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [FFmpegFact]
    public void Video_RetainsSegmentsOnCancellationResumesAndMuxesLosslessAudio()
    {
        string ffmpeg = Environment.GetEnvironmentVariable("INKMOTION_TEST_FFMPEG")!;
        string directory = Path.Combine(Path.GetTempPath(), $"inkmotion-ffmpeg-video-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string checkpoints = Path.Combine(directory, "segments");
        string input = Path.Combine(directory, "tone.wav");
        string output = Path.Combine(directory, "movie.mkv");
        try
        {
            WriteTone(input, 5.3);
            var project = new EditorProject { AudioTracks = [new() { AudioPath = input }] };
            var request = new VideoExportRequest(project, VideoExportProfile.Create(ExportResolution.P720, 29.97),
                VideoExportCodec.H264, output, 720, FFmpeg: new(ffmpeg, FFmpegVideoEncoder.Software,
                    FFmpegVideoContainer.Matroska, FFmpegVideoAudioCodec.Flac), CheckpointDirectory: checkpoints);
            using var cancellation = new CancellationTokenSource();
            var progress = new ActionProgress(update =>
            {
                if (update.Frame > 150) cancellation.Cancel();
            });
            File.WriteAllText(output, "Existing destination must survive cancellation.");
            Assert.Throws<OperationCanceledException>(() => VideoExporter.Export(request, progress, cancellation.Token));
            Assert.Equal("Existing destination must survive cancellation.", File.ReadAllText(output));
            string segment = Directory.GetFiles(checkpoints, "segment-*.mp4").Single();
            Assert.True(new FileInfo(segment).Length > 0);
            bool reused = false;
            VideoExportResult result = VideoExporter.Export(request,
                new ActionProgress(update => reused |= update.Stage.Contains("Reusing")), CancellationToken.None);
            Assert.True(reused);
            Assert.Equal("libx264", result.EncoderName);
            using JsonDocument probe = Probe(ffmpeg, output);
            JsonElement[] streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            Assert.Contains(streams, stream => stream.GetProperty("codec_name").GetString() == "flac");
            Assert.Contains(streams, stream => stream.GetProperty("codec_name").GetString() == "h264");
            Assert.InRange(double.Parse(probe.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture), 5.29, 5.36);
            Assert.Empty(Directory.GetFiles(checkpoints, "segment-*.mp4"));
        }
        finally
        {
            if (Directory.Exists(checkpoints))
            {
                foreach (string file in Directory.GetFiles(checkpoints)) File.Delete(file);
                Directory.Delete(checkpoints);
            }
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private sealed class ActionProgress(Action<VideoExportProgress> action) : IProgress<VideoExportProgress>
    {
        public void Report(VideoExportProgress value) => action(value);
    }

    private static void WriteTone(string path, double duration)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        for (int i = 0; i < 48000 * duration; i++) writer.WriteSample((float)(0.25 * Math.Sin(i * 2 * Math.PI * 440 / 48000)));
    }

    private static JsonDocument Probe(string ffmpeg, string path) => JsonDocument.Parse(Run(
        Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe"), "-v", "error", "-show_streams", "-show_format", "-of", "json", path));

    private static string Run(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using Process process = Process.Start(info)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "FFmpeg validation exceeded 60 seconds.");
        Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult();
    }
}
