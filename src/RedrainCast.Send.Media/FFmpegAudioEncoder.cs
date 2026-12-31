using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using FFmpeg.AutoGen;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;

namespace RedrainCast.Send.Media;

public sealed unsafe class FFmpegAudioEncoder : IDisposable
{
    private readonly object gate = new();
    private readonly string codec;
    private readonly PcmAudioFramer framer;
    private AVCodecContext* context;
    private SwrContext* converter;
    private AVFrame* frame;
    private long submitted;
    private bool emittedAccessUnit;
    private bool windowsEstimatedTiming;
    private long? sourceOriginUs;
    private long outputOrdinal;
    private readonly Queue<(long Sample, long Pts)> timestamps = [];
    private bool disposed;
    public JsonNode Configuration { get; }
    public int FrameSize { get; }
    public int InitialPadding { get; }
    public void EnableWindowsEstimatedTiming()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (submitted != 0 || sourceOriginUs.HasValue)
                throw new InvalidOperationException("Selected timing must be enabled before capture.");
            if (!processLoopbackClock)
                throw new NotSupportedException("Windows selected timing requires Process_Loopback capture.");
            CodedAudioTiming.ValidateFormat(codec, InitialPadding, FrameSize);
            windowsEstimatedTiming = true;
        }
    }
    private readonly bool processLoopbackClock;
    internal Action<CaptureAudioEvidence>? CaptureFrameObserved { get; set; }

    public FFmpegAudioEncoder(string codec, int bitrate) : this(codec, bitrate, false) { }

    internal FFmpegAudioEncoder(string codec, int bitrate, bool collectCaptureEvidence,
        bool processLoopbackSampleClock = false)
    {
        if (codec is not ("aac" or "opus")) throw new ArgumentException("Choose AAC or Opus.", nameof(codec));
        if (bitrate is < 6000 or > 512000) throw new ArgumentOutOfRangeException(nameof(bitrate));
        this.codec = codec;
        processLoopbackClock = processLoopbackSampleClock;
        SenderAudioRuntime.Initialize();
        try
        {
            var encoder = ffmpeg.avcodec_find_encoder_by_name(codec == "opus" ? "libopus" : "aac");
            if (encoder == null) throw new NotSupportedException($"Selected {codec} audio encoder is unavailable.");
            context = ffmpeg.avcodec_alloc_context3(encoder);
            if (context == null) throw new OutOfMemoryException();
            context->sample_rate = RecoveryAudio.Rate;
            context->sample_fmt = codec == "aac" ? AVSampleFormat.AV_SAMPLE_FMT_FLTP : AVSampleFormat.AV_SAMPLE_FMT_FLT;
            RequireSupportedFormat(encoder, context->sample_fmt);
            context->time_base = new() { num = 1, den = RecoveryAudio.Rate };
            context->bit_rate = bitrate;
            context->thread_count = 1;
            context->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            ffmpeg.av_channel_layout_default(&context->ch_layout, 2);
            if (codec == "aac") context->profile = ffmpeg.FF_PROFILE_AAC_LOW;
            else
            {
                SenderAudioRuntime.Check(ffmpeg.av_opt_set(context->priv_data, "application", "audio", 0), "Set Opus application");
                SenderAudioRuntime.Check(ffmpeg.av_opt_set(context->priv_data, "frame_duration", "20", 0), "Set Opus frame duration");
            }
            SenderAudioRuntime.Check(ffmpeg.avcodec_open2(context, encoder, null), $"Open {codec} audio encoder");
            FrameSize = context->frame_size;
            InitialPadding = context->initial_padding;
            if (context->sample_rate != RecoveryAudio.Rate || context->ch_layout.nb_channels != 2 ||
                context->sample_fmt != (codec == "aac" ? AVSampleFormat.AV_SAMPLE_FMT_FLTP : AVSampleFormat.AV_SAMPLE_FMT_FLT) ||
                FrameSize != (codec == "aac" ? 1024 : 960) || InitialPadding < 0 ||
                codec == "aac" && context->profile != ffmpeg.FF_PROFILE_AAC_LOW)
                throw new IOException("AUDIO_FAILED: encoder changed the requested audio format.");
            Configuration = CreateConfiguration();
            framer = new(FrameSize, collectCaptureEvidence, processLoopbackSampleClock);
            frame = ffmpeg.av_frame_alloc();
            if (frame == null) throw new OutOfMemoryException();
            frame->format = (int)context->sample_fmt;
            frame->sample_rate = context->sample_rate;
            frame->nb_samples = FrameSize;
            SenderAudioRuntime.Check(ffmpeg.av_channel_layout_copy(&frame->ch_layout, &context->ch_layout), "Copy encoder channel layout");
            SenderAudioRuntime.Check(ffmpeg.av_frame_get_buffer(frame, 0), "Allocate audio encoder frame");
            AVChannelLayout input;
            ffmpeg.av_channel_layout_default(&input, 2);
            try
            {
                SwrContext* resampler = null;
                SenderAudioRuntime.Check(ffmpeg.swr_alloc_set_opts2(&resampler, &context->ch_layout, context->sample_fmt,
                    RecoveryAudio.Rate, &input, AVSampleFormat.AV_SAMPLE_FMT_S16, RecoveryAudio.Rate, 0, null),
                    "Allocate encoder sample conversion");
                converter = resampler;
                SenderAudioRuntime.Check(ffmpeg.swr_init(converter), "Initialize encoder sample conversion");
            }
            finally { ffmpeg.av_channel_layout_uninit(&input); }
        }
        catch { Dispose(); throw; }
    }

    private void RequireSupportedFormat(AVCodec* encoder, AVSampleFormat sampleFormat)
    {
        void* formats = null;
        var count = 0;
        SenderAudioRuntime.Check(ffmpeg.avcodec_get_supported_config(context, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_FORMAT, 0, &formats, &count), "Query encoder sample formats");
        if (formats != null)
        {
            var supported = false;
            foreach (var format in new ReadOnlySpan<AVSampleFormat>(formats, count)) supported |= format == sampleFormat;
            if (!supported) throw new NotSupportedException($"Selected {codec} encoder does not support {sampleFormat}.");
        }
        void* rates = null;
        SenderAudioRuntime.Check(ffmpeg.avcodec_get_supported_config(context, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_RATE, 0, &rates, &count), "Query encoder sample rates");
        if (rates != null && !new ReadOnlySpan<int>(rates, count).Contains(RecoveryAudio.Rate))
            throw new NotSupportedException($"Selected {codec} encoder does not support 48 kHz.");
    }

    private JsonNode CreateConfiguration()
    {
        if (context->extradata == null || context->extradata_size is <= 0 or > 4096)
            throw new IOException("AUDIO_FAILED: encoder supplied no valid codec configuration.");
        var extra = new ReadOnlySpan<byte>(context->extradata, context->extradata_size).ToArray();
        var json = JsonData.Object(("codec", codec), ("sampleRate", RecoveryAudio.Rate), ("channels", 2));
        if (codec == "aac")
        {
            // Native AAC adds a redundant sync extension; the wire contract accepts plain AAC-LC GASpecificConfig.
            if (extra.Length < 2 || extra[0] != 0x11 || extra[1] != 0x90)
                throw new IOException("AUDIO_FAILED: encoder did not supply stereo 48 kHz AAC-LC AudioSpecificConfig.");
            extra = extra[..2];
        }
        else
        {
            if (extra.Length != 19 || !extra.AsSpan(0, 8).SequenceEqual("OpusHead"u8) ||
                extra[8] != 1 || extra[9] != 2 || extra[18] != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(extra.AsSpan(10)) != InitialPadding)
                throw new IOException("AUDIO_FAILED: libopus supplied incompatible OpusHead/delay.");
            json["codecDelayNs"] = InitialPadding * 1_000_000_000L / RecoveryAudio.Rate;
            json["seekPrerollNs"] = 80_000_000;
        }
        json["csd"] = JsonData.Value(new[] { Convert.ToBase64String(extra) });
        return json;
    }

    public IReadOnlyList<AudioPacket> Encode(AudioPacket pcm)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (windowsEstimatedTiming && !sourceOriginUs.HasValue)
            {
                new CodedAudioTiming(pcm.PtsUs, InitialPadding, 0, FrameSize).Validate(codec);
                sourceOriginUs = pcm.PtsUs;
            }
            var output = new List<AudioPacket>();
            foreach (var input in framer.Push(pcm))
            {
                if (CaptureFrameObserved is { } observe)
                    observe(input.CaptureEvidence ?? throw new IOException("Diagnostic capture framing is disabled."));
                SenderAudioRuntime.Check(ffmpeg.av_frame_make_writable(frame), "Acquire writable audio frame");
                fixed (byte* data = input.Data)
                {
                    var source = data;
                    var converted = ffmpeg.swr_convert(converter, frame->extended_data, FrameSize, &source, FrameSize);
                    SenderAudioRuntime.Check(converted, "Convert captured stereo s16le");
                    if (converted != FrameSize) throw new IOException("AUDIO_FAILED: encoder sample conversion delayed or lost samples.");
                }
                frame->pts = submitted;
                timestamps.Enqueue((submitted, input.PtsUs));
                if (timestamps.Count > 16)
                    throw new IOException("AUDIO_FAILED: encoder lookahead exceeded the bounded timestamp history.");
                submitted = checked(submitted + FrameSize);
                SenderAudioRuntime.Check(ffmpeg.avcodec_send_frame(context, frame), "Submit audio encoder frame");
                Drain(output);
            }
            return output;
        }
    }

    private void Drain(List<AudioPacket> output)
    {
        var packet = ffmpeg.av_packet_alloc();
        if (packet == null) throw new OutOfMemoryException();
        try
        {
            while (true)
            {
                var result = ffmpeg.avcodec_receive_packet(context, packet);
                if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) break;
                SenderAudioRuntime.Check(result, "Receive encoded audio");
                if (packet->size is <= 0 or > 262144 || packet->pts == ffmpeg.AV_NOPTS_VALUE ||
                    packet->duration != FrameSize || context->time_base.num != 1 || context->time_base.den != RecoveryAudio.Rate)
                    throw new IOException("AUDIO_FAILED: encoder supplied an invalid packet or timestamp.");
                var sample = packet->pts;
                var sourceSample = windowsEstimatedTiming ? outputOrdinal : sample;
                while (timestamps.Count > 1 && timestamps.ElementAt(1).Sample <= sourceSample) timestamps.Dequeue();
                var anchor = timestamps.Peek();
                CodedAudioTiming? timing = null;
                if (windowsEstimatedTiming)
                {
                    timing = new(sourceOriginUs!.Value, InitialPadding, outputOrdinal, FrameSize);
                    timing.Validate(codec);
                    if (sample != checked(outputOrdinal - InitialPadding) ||
                        checked(outputOrdinal + FrameSize) > submitted || anchor.Sample != outputOrdinal ||
                        anchor.Pts != CodedAudioTiming.Map(timing.OriginUs, outputOrdinal) ||
                        context->initial_padding != InitialPadding)
                        throw new IOException("AUDIO_FAILED: native encoder output does not match submitted source coverage.");
                }
                var pts = timing?.WirePtsUs ??
                    checked(anchor.Pts + (sample - anchor.Sample) * 1_000_000L / RecoveryAudio.Rate);
                if (pts < 0) throw new IOException("AUDIO_FAILED: encoder priming precedes the source clock origin.");
                var data = new ReadOnlySpan<byte>(packet->data, packet->size).ToArray();
                if (RecoveryAudio.Frames(codec, data, FrameSize) != FrameSize)
                    throw new IOException("AUDIO_FAILED: encoded audio duration differs from its timestamp cadence.");
                output.Add(new(data, pts)
                {
                    EncoderEpochFirstAccessUnit = !emittedAccessUnit,
                    CodedTiming = timing
                });
                if (timing is not null && !emittedAccessUnit)
                {
                    Configuration["estimatedSourcePcmOriginUs"] = timing.OriginUs.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (codec == "aac") Configuration["sourcePrimingFrames"] = InitialPadding;
                }
                if (windowsEstimatedTiming) outputOrdinal = checked(outputOrdinal + FrameSize);
                emittedAccessUnit = true;
                ffmpeg.av_packet_unref(packet);
            }
        }
        finally { ffmpeg.av_packet_free(&packet); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            // Cancellation discards the bounded partial/live tail rather than sending stale audio during teardown.
            var ownedFrame = frame; frame = null;
            if (ownedFrame != null) ffmpeg.av_frame_free(&ownedFrame);
            var ownedConverter = converter; converter = null;
            if (ownedConverter != null) ffmpeg.swr_free(&ownedConverter);
            var ownedContext = context; context = null;
            if (ownedContext != null) ffmpeg.avcodec_free_context(&ownedContext);
        }
    }
}

internal static unsafe class SenderAudioRuntime
{
    private static readonly object Gate = new();
    private static bool initialized;

    internal static void Initialize()
    {
        lock (Gate)
        {
            if (initialized) return;
            var architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64", Architecture.X64 => "x64",
                _ => throw new PlatformNotSupportedException("Native ARM64 or x64 is required.")
            };
            ffmpeg.RootPath = Path.Combine(AppContext.BaseDirectory, "native", $"win-{architecture}");
            if (!File.Exists(Path.Combine(ffmpeg.RootPath, "avcodec-61.dll")))
                throw new NotSupportedException("Pinned audio encoder runtime is missing. Run tools\\PrepareNative.ps1 and rebuild.");
            if (ffmpeg.avcodec_version() >> 16 != 61 || ffmpeg.avutil_version() >> 16 != 59 ||
                ffmpeg.swresample_version() >> 16 != 5)
                throw new NotSupportedException("FFmpeg 7.1 ABI is required for sender audio.");
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_QUIET);
            initialized = true;
        }
    }

    internal static void Check(int result, string operation)
    {
        if (result >= 0) return;
        var text = stackalloc byte[256];
        ffmpeg.av_strerror(result, text, 256);
        throw new IOException($"{operation}: {Marshal.PtrToStringUTF8((nint)text)}");
    }
}
