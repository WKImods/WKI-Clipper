using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

/// <summary>
/// Builds ffmpeg command-line strings from AppSettings. Single source of truth
/// for the capture/encode pipeline so the manual-record and replay-buffer
/// services stay in lock-step.
/// </summary>
public static class FFmpegCommandBuilder
{
    /// <summary>
    /// True while something on screen must stay out of the footage via
    /// WDA_EXCLUDEFROMCAPTURE — the crosshair, or a capture-excluded widget (WhatsApp).
    /// The capture path must then honour display affinity, which AMD's vsrc_amf does not.
    ///
    /// Deliberately independent of whether the widget is open: switching the pipeline
    /// only when it appears would put its first seconds into the buffer before the
    /// restarted capture takes over. Private beats the cheaper capture path.
    /// </summary>
    public static bool MustHonorCaptureExclusion(AppSettings settings)
        => settings.Crosshair.Enabled
        || settings.Widgets.Widgets.Exists(w => w.ExcludeFromCapture)
        || (settings.PerfOverlay.Enabled && settings.PerfOverlay.HideFromCapture);

    /// <summary>True when the settings could select AMD's own capture at all (opt-in + AMF encoder).</summary>
    public static bool AmfCaptureConfigured(AppSettings settings)
        => settings.Video.UseAmfCapture && settings.Video.Codec.Contains("amf");

    /// <summary>
    /// Build a recording command.
    /// </summary>
    /// <param name="audioPipeArgs">
    /// When non-null/empty, the audio input is taken from an external named pipe
    /// (already pre-mixed by <see cref="AudioPipeService"/>) and the dshow path
    /// is skipped entirely. The string must be a complete ffmpeg input fragment
    /// like <c>-f s16le -ar 48000 -ac 2 -i "\\.\pipe\WKI_Clipper_Audio_xyz"</c>.
    /// </param>
    /// <param name="source">
    /// The monitor to capture, resolved by <see cref="CaptureTargetResolver"/>: its DXGI output index is ddagrab's
    /// <c>output_idx</c>, its AMF index (only when certain) vsrc_amf's <c>monitor_index</c>, its size the Native bitrate.
    /// Used when no <paramref name="videoInputArgs"/> is supplied. Null = output 0 (the primary monitor), never AMF.
    /// </param>
    /// <param name="videoInputArgs">
    /// When non-null, the video comes from an external rawvideo named pipe
    /// (occlusion-proof WGC window capture via <see cref="VideoPipeService"/>)
    /// instead of ddagrab. Complete input fragment incl. -f/-pixel_format/
    /// -video_size/-framerate/-i.
    /// </param>
    /// <param name="keyframes">
    /// Keyframe placement for the replay buffer (<paramref name="segmentOutput"/> only; manual recordings never
    /// get keyframe arguments). The buffer passes <see cref="KeyframePolicy.Effective"/>; the encoder default adds nothing.
    /// </param>
    public static string Build(AppSettings settings, string outputPath, bool segmentOutput,
        int segmentDurationSec = 5, int segmentWrap = 12, IReadOnlyList<string>? audioPipeArgs = null,
        CaptureSource? source = null, string? videoInputArgs = null,
        KeyframeMode keyframes = KeyframeMode.EncoderDefault, bool mpegTsPipe = false)
    {
        var sb = new StringBuilder();
        sb.Append("-hide_banner -loglevel warning -nostats ");
        // Low-latency demuxer/muxer flags — kill ffmpeg's internal buffering so
        // PCM bytes from our pipe reach the encoder immediately instead of
        // sitting in a 500 ms-1 s queue (which manifests as audio lag in clips).
        sb.Append("-fflags +nobuffer+flush_packets -flags low_delay ");

        bool rawInput = !string.IsNullOrWhiteSpace(videoInputArgs);
        var (targetW, targetH) = GetResolution(settings.Video.Resolution);
        // Keyframe arguments only ever apply to the segmented buffer; "" for the encoder default.
        string keyframeArgs = segmentOutput
            ? KeyframePolicy.EncoderArgs(settings.Video.Codec, settings.Video.Framerate, segmentDurationSec, keyframes)
            : "";
        if (keyframeArgs.Length > 0) keyframeArgs += " ";

        // On AMD, AMF can capture the monitor itself and hand its own surfaces straight to
        // the encoder, so frames never leave the GPU. The ddagrab path has to copy every
        // frame down to system memory (hwdownload) and the encoder uploads it back: at
        // 3440x1440x4 bytes and 60 fps that is ~1.2 GB/s each way — bandwidth the game
        // needs too. Measured on this machine over 10 s of capture: 5.24 s of CPU on the
        // old path, 0.84 s on this one.
        // Restricted to full-monitor capture without downscale: scaling would need vpp_amf
        // (and cannot letterbox), and window capture comes through the rawvideo pipe anyway.
        //
        // Also excluded while the crosshair overlay or a capture-excluded widget (WhatsApp)
        // is in use: vsrc_amf IGNORES WDA_EXCLUDEFROMCAPTURE, so AMF's capture records the
        // aiming overlay into every clip, while ddagrab honours it. Verified side by side on
        // the same screen at the same moment - AMF frame had the crosshair, ddagrab frame
        // did not. Correct (and private) footage beats the cheaper capture path.
        //
        // On top of that the whole path is opt-in (Video.UseAmfCapture, default off): it is
        // driver-level, and a system-wide stutter that survived closing the app pointed at
        // it. ddagrab is the safe default; the speed-up is not worth an unexplained machine.
        // And only when the monitor's vsrc_amf index is certain (source.AmfIndex): its numbering is not DXGI's.
        bool amfNativeCapture = UsesAmfNativeCapture(settings, rawInput, source?.AmfIndex);

        if (rawInput)
        {
            // WGC window frames, already BGRA in system memory.
            sb.Append(videoInputArgs).Append(' ');
        }
        else if (amfNativeCapture)
        {
            sb.Append("-init_hw_device amf=amf0 -filter_hw_device amf0 ");
            sb.Append("-f lavfi -i \"vsrc_amf=monitor_index=").Append(source!.AmfIndex!.Value)
              .Append(":framerate=").Append(settings.Video.Framerate).Append("\" ");
        }
        else
        {
            // DXGI Desktop Duplication of the chosen monitor. Captures at native
            // resolution; any downscale happens in the -vf chain below.
            sb.Append("-f lavfi -i \"ddagrab=output_idx=").Append(source?.OutputIndex ?? 0)
              .Append(":framerate=").Append(settings.Video.Framerate).Append("\" ");
        }

        bool usePipe = audioPipeArgs != null && audioPipeArgs.Count > 0;
        int audioInputs = 0;
        var audioLabels = new List<string>();

        if (usePipe)
        {
            // One or more PCM pipes from AudioPipeService(s). A single pipe carries the
            // mixed mic+system stream; two pipes carry system (track 1) and mic (track 2)
            // separately. -itsoffset shifts audio timestamps to compensate WASAPI capture
            // lag (typical: -150 ms so audio lines up with the low-latency video); the
            // same offset applies to every audio input so the tracks stay aligned.
            double offsetSec = settings.Audio.OffsetMilliseconds / 1000.0;
            foreach (var pipeArg in audioPipeArgs!)
            {
                if (Math.Abs(offsetSec) > 0.001)
                    sb.Append("-itsoffset ").Append(offsetSec.ToString("0.000", CultureInfo.InvariantCulture)).Append(' ');
                sb.Append(pipeArg).Append(' ');
                audioInputs++;
            }
        }
        else
        {
            // Legacy fallback: dshow with explicit device names (requires Stereo Mix
            // or VB-CABLE for system loopback). Kept for safety.
            if (settings.Audio.RecordSystemSound && !string.IsNullOrWhiteSpace(settings.Audio.SystemDeviceId)
                && settings.Audio.SystemDeviceId != "default")
            {
                sb.Append("-f dshow -i audio=\"").Append(EscapeForDshow(settings.Audio.SystemDeviceId)).Append("\" ");
                audioLabels.Add($"[{1 + audioInputs}:a]");
                audioInputs++;
            }
            if (settings.Audio.RecordMicrophone && !string.IsNullOrWhiteSpace(settings.Audio.MicDeviceId)
                && settings.Audio.MicDeviceId != "default")
            {
                sb.Append("-f dshow -i audio=\"").Append(EscapeForDshow(settings.Audio.MicDeviceId)).Append("\" ");
                audioLabels.Add($"[{1 + audioInputs}:a]");
                audioInputs++;
            }
        }

        // Audio mapping
        if (usePipe && audioInputs > 0)
        {
            // Video is input 0; each PCM pipe is its own output audio track.
            sb.Append("-map 0:v ");
            for (int i = 0; i < audioInputs; i++) sb.Append("-map ").Append(i + 1).Append(":a ");
        }
        else if (audioInputs > 1)
        {
            sb.Append("-filter_complex \"");
            foreach (var lbl in audioLabels) sb.Append(lbl);
            sb.Append("amix=inputs=").Append(audioInputs).Append(":duration=longest:dropout_transition=2[aout]\" ");
            sb.Append("-map 0:v -map \"[aout]\" ");
        }
        else if (audioInputs == 1)
        {
            sb.Append("-map 0:v -map 1:a ");
        }
        else
        {
            sb.Append("-map 0:v ");
        }

        // Effective bitrate (monitor-aware for the Native preset).
        int bitrate = EffectiveBitrate(settings, source);

        // ddagrab delivers frames on the GPU (d3d11); hwdownload brings them to sysmem.
        string codec = settings.Video.Codec;
        bool isAmf   = codec.Contains("amf");
        bool isNvenc = codec.Contains("nvenc");
        bool isQsv   = codec.Contains("qsv");
        bool isHwAccel = IsHardwareEncoder(codec);

        // vsrc_amf already produces AMF surfaces the encoder takes as they are. A filter
        // here would drag the frame back through system memory and undo the whole point,
        // so that chain stays empty.
        if (!amfNativeCapture)
        {
            // ddagrab → D3D11 textures. AMF/NVENC/QSV can't consume D3D11
            // textures directly (SubmitInput error 18 — re-confirmed on ffmpeg 8.1,
            // and hwmap to an AMF device fails too), so hwdownload is required.
            // Rawvideo frames are already BGRA in system memory — no hwdownload.
            sb.Append("-vf \"").Append(rawInput ? "" : "hwdownload,format=bgra,")
              .Append(PictureFilters(codec, targetW, targetH)).Append("\" ");
        }

        if (isHwAccel)
        {
            sb.Append("-c:v ").Append(codec).Append(' ');
            if (isAmf)
            {
                sb.Append("-quality balanced -rc cbr ");
            }
            else if (isNvenc)
            {
                sb.Append("-preset p4 -rc cbr ");
            }
            else if (isQsv)
            {
                sb.Append("-preset medium ");
            }
            sb.Append("-b:v ").Append(bitrate).Append(' ');
            sb.Append(keyframeArgs);
        }
        else
        {
            // CPU encoder (libx264 / libx265)
            sb.Append("-c:v ").Append(codec).Append(' ');
            // tune zerolatency = no lookahead, no B-frames → no 670 ms encoder queue.
            sb.Append("-preset veryfast -tune zerolatency ");
            sb.Append("-b:v ").Append(bitrate).Append(' ');
            sb.Append(keyframeArgs);
            sb.Append("-pix_fmt yuv420p ");
        }

        if (audioInputs > 0)
        {
            sb.Append("-c:a aac -b:a 192k ");
        }

        if (segmentOutput && mpegTsPipe)
        {
            // RAM buffer: one continuous MPEG-TS on stdout, split into segments in memory (MpegTsSegmenter).
            sb.Append(MpegTsPipeMuxerArgs);
        }
        else if (segmentOutput)
        {
            sb.Append(SegmentMuxerArgs(segmentDurationSec, segmentWrap,
                KeyframePolicy.SegmentTimeDelta(settings.Video.Framerate, keyframes)));
            sb.Append('"').Append(outputPath).Append('"');
        }
        else
        {
            sb.Append("-movflags +faststart ");
            sb.Append('"').Append(outputPath).Append('"');
        }

        return sb.ToString();
    }

    // Every recording (vsrc_amf aside) is BT.709 with limited range, and says so. Left alone, the encoder or ffmpeg's automatic
    // conversion chooses matrix and range from the labels of the captured pictures, and those are RGB (ddagrab) or missing
    // (WGC): hevc_amf, and h264_amf for a window, wrote limited values labelled as full range - black (0,0,0) played back as
    // (16,16,16) - and libx264 wrote BT.601 without a label for a window, which players take for BT.709.
    private const string ToBt709 = "out_color_matrix=bt709:out_range=tv";
    private const string Bt709Label = "setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709";

    /// <summary>
    /// The filters from the captured BGRA picture to what the encoder gets. With a preset (size > 0) the picture is scaled to
    /// fit and gets black bars, so a 21:9 ultrawide lands in a 16:9 clip without cropping. Converting to the encoder's format
    /// in the same step costs less than half the CPU time of scaling BGRA (3440x1440 to 1080p: 18 instead of 54 ms per picture).
    /// </summary>
    private static string PictureFilters(string codec, int width, int height)
    {
        string format = "format=" + (IsHardwareEncoder(codec) ? "nv12" : "yuv420p");
        if (width > 0 && height > 0)
            return $"scale={width}:{height}:force_original_aspect_ratio=decrease:{ToBt709},{format}," +
                   $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:black,setsar=1,{Bt709Label}";

        // At native size there is nothing to save. AMF converts BGRA on its own and goes by the label of the pictures, so the
        // label is enough: 6 instead of 19 ms per picture. What NVENC and QSV do with BGRA is not known well enough for that.
        return codec.Contains("amf") ? Bt709Label : $"scale={ToBt709},{format},{Bt709Label}";
    }

    private static bool IsHardwareEncoder(string codec)
        => codec.Contains("amf") || codec.Contains("nvenc") || codec.Contains("qsv");

    /// <summary>
    /// Process priority of a recording ffmpeg; null = leave it at Normal. Next to a game that keeps every core busy, a
    /// recording at Normal priority got 15 of 60 pictures per second through its few milliseconds of work each. With a
    /// hardware encoder that work is small (copy, scale, mux), so it may go first. libx264/libx265 use every core they get:
    /// raised, they would take them from the game.
    /// </summary>
    internal static ProcessPriorityClass? RecordingPriority(string codec)
        => IsHardwareEncoder(codec) ? ProcessPriorityClass.AboveNormal : null;

    // -map 0 copies ALL streams (video + every audio track). Without it the concat
    // demuxer keeps only one audio stream per output, which would silently drop the
    // second track of a separate-mic-track recording. Harmless for single-track clips.
    // -f mp4 is explicit because the output is written as "<name>.mp4.part" (renamed on success):
    // ffmpeg would otherwise guess the container from the ".part" extension and fail.
    //
    // faststart: moves the moov atom to the front with a second full rewrite of the file. Right for small clips
    // (Discord inline playback), wasteful for a multi-GB clip - see ClipSavePolicy.UseFaststart.
    // chaptersFile: an ffmetadata file (ClipStitcher.ChapterMetadata) read as a second input; -map_chapters 1 takes
    // the chapters from it. The concat demuxer has no chapter option of its own. The mp4 muxer then writes both the
    // Nero chpl atom and a QuickTime text track, so downstream jobs must map 0:v/0:a (or -dn), never a blind -map 0.
    //
    // audioVideoOnly: for MPEG-TS inputs (RAM buffer) only video and audio are taken (-map 0:v -map 0:a?): a TS can carry
    // other streams, and the mp4 muxer must never get a blind -map 0 of it. Every audio track is still kept.
    public static string BuildConcat(string listFilePath, string outputPath, bool faststart = true, string? chaptersFile = null,
        bool audioVideoOnly = false)
    {
        var sb = new StringBuilder("-hide_banner -loglevel warning -f concat -safe 0 -i \"");
        sb.Append(listFilePath).Append("\" ");
        bool chapters = !string.IsNullOrWhiteSpace(chaptersFile);
        if (chapters) sb.Append("-f ffmetadata -i \"").Append(chaptersFile).Append("\" ");
        sb.Append(audioVideoOnly ? "-map 0:v -map 0:a? " : "-map 0 ");
        if (chapters) sb.Append("-map_chapters 1 ");
        sb.Append("-c copy ");
        if (faststart) sb.Append("-movflags +faststart ");
        sb.Append("-f mp4 \"").Append(outputPath).Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// A silent stand-in for one audio pipe, in the pipes' own format (48 kHz stereo) and paced like them (-re). A buffer that
    /// goes on without sound keeps its tracks this way: footage with another number of tracks never joins one clip.
    /// </summary>
    internal const string SilentAudioInput = "-re -f lavfi -i anullsrc=channel_layout=stereo:sample_rate=48000";

    // -fps_mode vfr: the segment muxer makes ffmpeg default to a constant frame rate, i.e. every picture the capture missed
    // is encoded again as a duplicate. With an encoder a little too slow for the set rate, the duplicates cost the time the
    // next pictures needed: measured with 42 of 60 fps, the footage fell to 3-6 new pictures per second.
    // setts: a missing picture right before a key frame would otherwise not be part of any segment - the file would end one
    // frame after its last picture and the stitched clip would start the next segment too early, over the old sound. The
    // last packet of a segment is followed by the picture that starts the next file, so it gets the time up to that picture
    // as its duration (read by Mp4Index.VideoEndSeconds). pts and dts must be named: setts defaults both to the dts, which
    // would undo the order of B-frames.
    private const string KeepRealPictureTimes =
        "-fps_mode vfr -bsf:v setts=pts=PTS:dts=DTS:duration='if(gt(NEXT_PTS,PTS),NEXT_PTS-PTS,DURATION)' ";

    /// <summary>
    /// The segment-muxer part of the buffer command, trailing space included (the output path follows). The optional
    /// <c>-segment_time_delta</c> lets a keyframe slightly before the boundary (half a frame) still cut the segment.
    /// </summary>
    internal static string SegmentMuxerArgs(int segmentSeconds, int wrap, double? timeDelta)
    {
        var sb = new StringBuilder("-f segment ").Append(KeepRealPictureTimes);
        sb.Append("-segment_time ").Append(segmentSeconds).Append(' ');
        sb.Append("-segment_wrap ").Append(wrap).Append(' ');
        if (timeDelta is { } d)
            sb.Append("-segment_time_delta ").Append(d.ToString("0.######", CultureInfo.InvariantCulture)).Append(' ');
        sb.Append("-reset_timestamps 1 ");
        sb.Append("-segment_format mp4 ");
        return sb.ToString();
    }

    /// <summary>
    /// The muxer part of the RAM buffer command. -pes_payload_size 0 writes every audio frame as its own PES instead of
    /// bundling ~100 ms: a RAM segment starts at a video key frame and the audio from before it is trimmed per PES, so the
    /// fine grain keeps that trim to one AAC frame. ffmpeg sets the random_access_indicator on every key frame and repeats
    /// PAT/PMT right before it - that is where the segments are cut.
    /// </summary>
    internal const string MpegTsPipeMuxerArgs = "-f mpegts -pes_payload_size 0 pipe:1";

    /// <summary>The highest effective video bitrate over all monitors (a stable estimate across Alt-Tabs in Auto mode).</summary>
    internal static int MaxEffectiveBitrate(AppSettings settings)
    {
        long pixels = 0;
        try
        {
            foreach (var screen in Screen.AllScreens)
                pixels = Math.Max(pixels, (long)screen.Bounds.Width * screen.Bounds.Height);
        }
        catch { }
        return BitrateForPixels(settings, pixels > 0 ? pixels : WqhdPixels);
    }

    /// <summary>
    /// True when AMD's own screen capture (vsrc_amf) would be used: opted in, AMF encoder, full-monitor capture
    /// without downscale (a window comes through the rawvideo pipe), and nothing that must stay out of the footage.
    /// Part of the segment identity: this path and ddagrab/WGC give the encoder different input.
    /// </summary>
    /// <remarks>
    /// Without a monitor this only says whether the settings select it (the clicker label asks that, conservatively);
    /// the capture itself uses the overload with the monitor's AMF index.
    /// </remarks>
    internal static bool UsesAmfNativeCapture(AppSettings s, bool rawInput)
    {
        var (w, h) = GetResolution(s.Video.Resolution);
        bool needScale = w > 0 && h > 0;
        return AmfCaptureConfigured(s) && !rawInput && !needScale && !MustHonorCaptureExclusion(s);
    }

    /// <summary>
    /// <see cref="UsesAmfNativeCapture(AppSettings, bool)"/> for a monitor whose vsrc_amf index is
    /// <paramref name="amfIndex"/>: null (the mapping is not certain, decision 6) keeps ddagrab - AMF would record a
    /// guessed monitor. Logged once per run.
    /// </summary>
    internal static bool UsesAmfNativeCapture(AppSettings s, bool rawInput, int? amfIndex)
    {
        if (!UsesAmfNativeCapture(s, rawInput)) return false;
        if (amfIndex is not null) return true;
        if (Interlocked.Exchange(ref _amfSkipLogged, 1) == 0)
            Logger.Info("AMF capture skipped: monitor mapping not certain");
        return false;
    }

    private static int _amfSkipLogged;

    /// <summary>
    /// Turns the LAST <paramref name="durationSec"/> seconds of a source video into a
    /// looping GIF. A two-pass palette (palettegen → paletteuse in one filter graph)
    /// keeps quality high at a sane size. -sseof seeks from the END of the source, so
    /// only the final seconds are used; if the source is shorter it is used whole.
    /// </summary>
    public static string BuildGif(string sourcePath, string outputPath, int durationSec, int fps, int width)
    {
        durationSec = Math.Clamp(durationSec, 1, 30);
        fps = Math.Clamp(fps, 5, 30);
        string scale = width > 0 ? $"scale={width}:-1:flags=lanczos," : "";
        string vf = $"fps={fps},{scale}split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=3";
        return $"-hide_banner -loglevel warning -sseof -{durationSec} -i \"{sourcePath}\" -t {durationSec} " +
               $"-vf \"{vf}\" -f gif -loop 0 -y \"{outputPath}\"";   // -f gif: output is "<name>.gif.part"
    }

    /// <summary>
    /// Re-encodes a clip to fit a size limit (Discord). Only meant to run through
    /// <see cref="FFmpegJobRunner"/>, which owns the overwrite policy (so there is no -y here), the
    /// progress flags and the ".part" rename; the output must be the runner's part path, and the
    /// muxer is named because ffmpeg cannot infer it from ".part".
    ///
    /// The video is mapped explicitly (<c>0:v:0</c>) and so is the audio - never <c>-map 0</c>: long
    /// clips can carry data tracks (chapter markers) that a Discord upload must not contain.
    /// </summary>
    public static string BuildCompress(CompressCommand c)
    {
        if (c.Pass is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(c), "Pass must be 0, 1 or 2.");
        if (c.Pass != 0 && c.Encoder != CompressEncoder.X264)
            throw new ArgumentException("Only the software encoder has a file pass.", nameof(c));
        if (c.Pass != 0 && string.IsNullOrWhiteSpace(c.PassLogFile))
            throw new ArgumentException("A 2-pass encode needs a stats file.", nameof(c));
        if (c.Width <= 0) throw new ArgumentOutOfRangeException(nameof(c), "Width must be positive.");
        if (c.Fps <= 0) throw new ArgumentOutOfRangeException(nameof(c), "Fps must be positive.");
        if (c.VideoBps <= 0) throw new ArgumentOutOfRangeException(nameof(c), "VideoBps must be positive.");

        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("-hide_banner -loglevel warning ");
        if (c.HwDecode) sb.Append("-hwaccel d3d11va ");
        sb.Append("-i \"").Append(c.InputPath).Append("\" -map 0:v:0 ");
        sb.Append("-vf \"scale=").Append(c.Width.ToString(inv)).Append(":-2:flags=bicubic,fps=")
          .Append(c.Fps.ToString(inv)).Append(",format=yuv420p\" ");

        bool audio = c.Pass != 1 && c.AudioKbps > 0 && c.AudioTrackCount > 0;
        if (audio && c.AudioTrackCount >= 2)
            sb.Append("-filter_complex \"[0:a:0][0:a:1]amix=inputs=2:duration=longest:normalize=0[a]\" -map \"[a]\" ");
        else if (audio)
            sb.Append("-map 0:a:0? ");

        string v = c.VideoBps.ToString(inv);
        string buffer = (c.VideoBps * 2).ToString(inv);
        switch (c.Encoder)
        {
            case CompressEncoder.Amf:
                sb.Append("-c:v h264_amf -usage transcoding -quality quality -profile:v high -rc cbr -enforce_hrd 1 -b:v ")
                  .Append(v).Append(' ');
                break;
            case CompressEncoder.Nvenc:
                sb.Append("-c:v h264_nvenc -preset p5 -tune hq -rc cbr -b:v ").Append(v)
                  .Append(" -maxrate ").Append(v).Append(" -bufsize ").Append(buffer).Append(' ');
                break;
            case CompressEncoder.Qsv:
                sb.Append("-c:v h264_qsv -preset medium -b:v ").Append(v)
                  .Append(" -maxrate ").Append(v).Append(" -bufsize ").Append(buffer).Append(' ');
                break;
            default:
                sb.Append("-c:v libx264 -preset medium -b:v ").Append(v).Append(' ');
                if (c.Pass != 0) sb.Append("-pass ").Append(c.Pass.ToString(inv)).Append(" -passlogfile \"").Append(c.PassLogFile).Append("\" ");
                if (c.Threads is > 0) sb.Append("-threads ").Append(c.Threads.Value.ToString(inv)).Append(' ');
                break;
        }

        if (c.Pass == 1)
        {
            // Measuring pass: the stats file is the product, the video goes nowhere.
            sb.Append("-an -f null NUL");
            return sb.ToString();
        }

        if (audio)
            sb.Append("-c:a aac -b:a ").Append(c.AudioKbps.ToString(inv)).Append("k -ar 48000 -ac 2 ");
        else
            sb.Append("-an ");
        sb.Append("-movflags +faststart -f mp4 \"").Append(c.OutputPath).Append('"');
        return sb.ToString();
    }

    // hwdownload,format=bgra is REQUIRED: ddagrab emits D3D11 GPU frames the PNG
    // encoder can't consume (ffmpeg exits with "Impossible to convert ... src: d3d11"),
    // same as every recording path. Without it the grab fails and falls back to a
    // black GDI capture for fullscreen games.
    /// <param name="outputIndex">The monitor's DXGI output on the default adapter (<see cref="CaptureSource.OutputIndex"/>).</param>
    public static string BuildScreenshot(string outputPath, int outputIndex)
        => $"-hide_banner -loglevel warning -f lavfi -i \"ddagrab=output_idx={outputIndex}:framerate=1\" -vf \"hwdownload,format=bgra\" -frames:v 1 -y \"{outputPath}\"";

    public static string BuildThumbnail(string videoPath, string thumbnailPath, int width = 320)
        => $"-hide_banner -loglevel error -ss 1 -i \"{videoPath}\" -frames:v 1 -vf \"scale={width}:-1\" -y \"{thumbnailPath}\"";

    /// <summary>
    /// Effective video bitrate. For fixed resolutions it uses the quality-preset
    /// table; for Native it scales the WQHD base by the captured monitor's current
    /// pixel count (<paramref name="source"/>; unknown = WQHD) so an ultrawide
    /// (e.g. 3440×1440) isn't under-allocated.
    /// </summary>
    internal static int EffectiveBitrate(AppSettings settings, CaptureSource? source)
        => BitrateForPixels(settings, source is { Width: > 0, Height: > 0 } ? (long)source.Width * source.Height : WqhdPixels);

    private const long WqhdPixels = 2560L * 1440;

    private static int BitrateForPixels(AppSettings settings, long pixels)
    {
        if (settings.Video.Quality == QualityPreset.Custom)
            return settings.Video.Bitrate;
        if (settings.Video.Resolution != ResolutionPreset.Native)
            return QualityPresets.ComputeBitrate(settings.Video.Quality, settings.Video.Resolution);

        int wqhdBitrate = QualityPresets.ComputeBitrate(settings.Video.Quality, ResolutionPreset.WQHD);
        double factor = Math.Clamp((double)pixels / WqhdPixels, 0.6, 2.2);
        return (int)(wqhdBitrate * factor);
    }

    private static (int w, int h) GetResolution(ResolutionPreset preset) => preset switch
    {
        ResolutionPreset.FullHD => (1920, 1080),
        ResolutionPreset.WQHD => (2560, 1440),
        ResolutionPreset.UHD => (3840, 2160),
        ResolutionPreset.Native => (0, 0),
        _ => (0, 0)
    };

    private static string EscapeForDshow(string deviceName)
        => deviceName.Replace("\"", "\\\"");
}
