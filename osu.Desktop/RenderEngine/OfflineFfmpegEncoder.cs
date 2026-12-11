using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using osu.Framework.Logging;

namespace osu.Desktop.RenderEngine
{
    /// <summary>
    /// Принимает сырые RGBA кадры OpenGL (через асинхронный пул буферов) прямо в FFmpeg stdin
    /// и синхронно записывает f32le PCM из BASS GlobalMixer в файл, после чего быстро муксит финальный MP4.
    /// </summary>
    internal sealed class OfflineFfmpegEncoder : IDisposable
    {
        private readonly OfflineRenderOptions options;
        private readonly int width;
        private readonly int height;
        private readonly int frameByteSize;
        private readonly int audioFrequency;
        private readonly int audioChannels;
        private readonly bool audioIsFloat;

        private readonly string videoTempPath;
        private readonly string audioTempPath;

        private readonly ConcurrentBag<byte[]> freeBuffers = new ConcurrentBag<byte[]>();
        private readonly BlockingCollection<byte[]> frameQueue = new BlockingCollection<byte[]>(boundedCapacity: 8);

        private Process? videoFfmpeg;
        private Thread? videoWriterThread;
        private FileStream? audioFileStream;
        private BufferedStream? audioBufferedStream;
        private readonly StringBuilder videoFfmpegErr = new StringBuilder();
        private readonly Stopwatch wallClock = new Stopwatch();

        private bool started;
        private bool finalized;
        private bool disposed;

        public long VideoFramesWritten { get; private set; }
        public long AudioBytesWritten { get; private set; }
        public string SelectedEncoder { get; private set; } = "libx264";
        public string? LastError { get; private set; }

        public OfflineFfmpegEncoder(
            OfflineRenderOptions options,
            int actualWidth,
            int actualHeight,
            int audioFrequency,
            int audioChannels,
            bool audioIsFloat)
        {
            this.options = options;
            width = actualWidth & ~1;
            height = actualHeight & ~1;
            frameByteSize = width * height * 4;
            this.audioFrequency = audioFrequency;
            this.audioChannels = audioChannels;
            this.audioIsFloat = audioIsFloat;

            string dir = Path.GetDirectoryName(options.OutputPath) ?? ".";
            Directory.CreateDirectory(dir);
            string baseName = Path.GetFileNameWithoutExtension(options.OutputPath);
            videoTempPath = Path.Combine(dir, $".{baseName}.video.mp4");
            audioTempPath = Path.Combine(dir, $".{baseName}.audio.raw");

            for (int i = 0; i < 10; i++)
                freeBuffers.Add(new byte[frameByteSize]);
        }

        public void Start()
        {
            if (started)
                return;

            started = true;
            SelectedEncoder = chooseBestEncoder(options.Encoder);
            Logger.Log($"OfflineRender: starting FFmpeg encoder '{SelectedEncoder}' ({width}x{height} @ {options.Fps}fps, audio {audioFrequency}Hz {audioChannels}ch {(audioIsFloat ? "f32le" : "s16le")})", LoggingTarget.Runtime, LogLevel.Important);

            audioFileStream = new FileStream(audioTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            audioBufferedStream = new BufferedStream(audioFileStream, 262144);

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
            };

            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("warning");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("rawvideo");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("rgba");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add($"{width}x{height}");
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(options.Fps.ToString());
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("pipe:0");

            // OpenGL GL.ReadPixels читает снизу вверх — переворачиваем vflip и переводим в BT.709
            string vf = width > 1280
                ? "vflip,scale=1280:-2:out_color_matrix=bt709:flags=bilinear"
                : "vflip,scale=out_color_matrix=bt709";
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add(vf);

            appendVideoCodecArgs(psi, SelectedEncoder, options.Crf, options.VideoBitrateKbps, options.Fps);

            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(options.Fps.ToString());
            psi.ArgumentList.Add("-fps_mode");
            psi.ArgumentList.Add("cfr");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-colorspace");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-color_primaries");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-color_trc");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-an");
            psi.ArgumentList.Add(videoTempPath);

            videoFfmpeg = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить процесс FFmpeg.");
            videoFfmpeg.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (videoFfmpegErr)
                        videoFfmpegErr.AppendLine(e.Data);
                }
            };
            videoFfmpeg.BeginErrorReadLine();

            videoWriterThread = new Thread(writeVideoLoop)
            {
                Name = "OfflineRender-VideoPipe",
                IsBackground = true,
            };
            videoWriterThread.Start();
            wallClock.Start();
        }

        public byte[] RentFrameBuffer()
            => freeBuffers.TryTake(out byte[]? buf) ? buf : new byte[frameByteSize];

        public void SubmitVideoFrame(byte[] rgbaBuffer)
        {
            if (!started || finalized || disposed)
            {
                freeBuffers.Add(rgbaBuffer);
                return;
            }

            try
            {
                frameQueue.Add(rgbaBuffer);
                VideoFramesWritten++;
            }
            catch
            {
                freeBuffers.Add(rgbaBuffer);
            }
        }

        public void WriteAudioBytes(byte[] buffer, int count)
        {
            if (!started || finalized || disposed || audioBufferedStream == null || count <= 0)
                return;

            audioBufferedStream.Write(buffer, 0, count);
            AudioBytesWritten += count;
        }

        private void writeVideoLoop()
        {
            try
            {
                Stream stdin = videoFfmpeg!.StandardInput.BaseStream;
                foreach (byte[] frame in frameQueue.GetConsumingEnumerable())
                {
                    try
                    {
                        stdin.Write(frame, 0, frameByteSize);
                    }
                    finally
                    {
                        freeBuffers.Add(frame);
                    }
                }
                stdin.Flush();
                videoFfmpeg.StandardInput.Close();
            }
            catch (Exception ex)
            {
                LastError = $"Video pipe error: {ex.Message}";
                Logger.Error(ex, "OfflineRender video writer failed");
            }
        }

        public bool FinishAndMux()
        {
            if (!started || finalized)
                return false;

            finalized = true;
            wallClock.Stop();

            try
            {
                frameQueue.CompleteAdding();
                videoWriterThread?.Join(TimeSpan.FromSeconds(30));

                if (videoFfmpeg != null)
                {
                    if (!videoFfmpeg.WaitForExit(60000))
                    {
                        try { videoFfmpeg.Kill(true); } catch { }
                        LastError = "FFmpeg video encode timed out.";
                        return false;
                    }

                    if (videoFfmpeg.ExitCode != 0 || !File.Exists(videoTempPath))
                    {
                        string errTail;
                        lock (videoFfmpegErr)
                            errTail = videoFfmpegErr.ToString();
                        LastError = $"FFmpeg video encode failed (code {videoFfmpeg.ExitCode}): {errTail}";
                        Logger.Log(LastError, LoggingTarget.Runtime, LogLevel.Error);
                        return false;
                    }
                }

                audioBufferedStream?.Flush();
                audioBufferedStream?.Dispose();
                audioBufferedStream = null;
                audioFileStream?.Dispose();
                audioFileStream = null;

                bool hasAudio = File.Exists(audioTempPath) && new FileInfo(audioTempPath).Length > 0;

                if (hasAudio)
                {
                    var muxPsi = new ProcessStartInfo
                    {
                        FileName = "ffmpeg",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                    };

                    muxPsi.ArgumentList.Add("-y");
                    muxPsi.ArgumentList.Add("-loglevel");
                    muxPsi.ArgumentList.Add("warning");
                    muxPsi.ArgumentList.Add("-i");
                    muxPsi.ArgumentList.Add(videoTempPath);
                    muxPsi.ArgumentList.Add("-f");
                    muxPsi.ArgumentList.Add(audioIsFloat ? "f32le" : "s16le");
                    muxPsi.ArgumentList.Add("-ar");
                    muxPsi.ArgumentList.Add(audioFrequency.ToString());
                    muxPsi.ArgumentList.Add("-ac");
                    muxPsi.ArgumentList.Add(audioChannels.ToString());
                    muxPsi.ArgumentList.Add("-i");
                    muxPsi.ArgumentList.Add(audioTempPath);
                    muxPsi.ArgumentList.Add("-c:v");
                    muxPsi.ArgumentList.Add("copy");
                    muxPsi.ArgumentList.Add("-c:a");
                    muxPsi.ArgumentList.Add("aac");
                    muxPsi.ArgumentList.Add("-b:a");
                    muxPsi.ArgumentList.Add("128k");
                    muxPsi.ArgumentList.Add("-shortest");
                    muxPsi.ArgumentList.Add("-movflags");
                    muxPsi.ArgumentList.Add("+faststart");
                    muxPsi.ArgumentList.Add(options.OutputPath);

                    using var muxProc = Process.Start(muxPsi) ?? throw new InvalidOperationException("Не удалось запустить FFmpeg mux.");
                    string muxErr = muxProc.StandardError.ReadToEnd();
                    muxProc.WaitForExit(60000);

                    if (muxProc.ExitCode != 0 || !File.Exists(options.OutputPath))
                    {
                        LastError = $"FFmpeg mux failed (code {muxProc.ExitCode}): {muxErr}";
                        Logger.Log(LastError, LoggingTarget.Runtime, LogLevel.Error);
                        return false;
                    }
                }
                else
                {
                    if (File.Exists(options.OutputPath))
                        File.Delete(options.OutputPath);
                    File.Move(videoTempPath, options.OutputPath);
                }

                double videoSec = VideoFramesWritten / (double)options.Fps;
                double realSec = Math.Max(0.01, wallClock.Elapsed.TotalSeconds);
                double speedup = videoSec / realSec;
                double sizeMb = File.Exists(options.OutputPath) ? new FileInfo(options.OutputPath).Length / (1024.0 * 1024.0) : 0;

                Logger.Log(
                    $"OfflineRender DONE: {VideoFramesWritten} frames ({videoSec:F2}s) rendered in {realSec:F2}s ({speedup:F2}x realtime) via {SelectedEncoder}, size={sizeMb:F2} MB",
                    LoggingTarget.Runtime,
                    LogLevel.Important);

                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Logger.Error(ex, "OfflineRender FinishAndMux error");
                return false;
            }
            finally
            {
                try { if (File.Exists(videoTempPath)) File.Delete(videoTempPath); } catch { }
                try { if (File.Exists(audioTempPath)) File.Delete(audioTempPath); } catch { }
            }
        }

        private static string chooseBestEncoder(string requested)
        {
            string[] candidates = requested switch
            {
                "nvenc" or "h264_nvenc" => new[] { "h264_nvenc", "libx264" },
                "amf" or "h264_amf" => new[] { "h264_amf", "libx264" },
                "qsv" or "h264_qsv" => new[] { "h264_qsv", "libx264" },
                "x264" or "libx264" => new[] { "libx264" },
                // По умолчанию используем libx264: на многоядерном CPU кодирует 720p60 на 300-600+ FPS,
                // при этом картинка в 2-3x чётче h264_amf на том же битрейте и даёт идеальный стриминг в Telegram.
                _ => new[] { "libx264" },
            };

            foreach (string enc in candidates)
            {
                if (enc == "libx264" || probeEncoder(enc))
                    return enc;
            }

            return "libx264";
        }

        private static bool probeEncoder(string encoderName)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("lavfi");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add("color=c=black:s=256x256:r=30:d=0.05");
                psi.ArgumentList.Add("-frames:v");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add(encoderName);
                psi.ArgumentList.Add("-pix_fmt");
                psi.ArgumentList.Add("yuv420p");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("null");
                psi.ArgumentList.Add("-");

                using var proc = Process.Start(psi);
                if (proc == null)
                    return false;
                proc.WaitForExit(5000);
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private static void appendVideoCodecArgs(ProcessStartInfo psi, string encoder, int crf, int bitrateKbps, int fps)
        {
            int gop = Math.Max(30, fps * 2);

            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add(encoder);
            psi.ArgumentList.Add("-profile:v");
            psi.ArgumentList.Add("high");
            psi.ArgumentList.Add("-level:v");
            psi.ArgumentList.Add("4.1");
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add(gop.ToString());

            if (encoder == "h264_nvenc")
            {
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("p4");
                psi.ArgumentList.Add("-bf");
                psi.ArgumentList.Add("2");
                if (bitrateKbps > 0)
                {
                    psi.ArgumentList.Add("-rc");
                    psi.ArgumentList.Add("vbr");
                    psi.ArgumentList.Add("-cq");
                    psi.ArgumentList.Add(crf.ToString());
                    psi.ArgumentList.Add("-b:v");
                    psi.ArgumentList.Add("0");
                    psi.ArgumentList.Add("-maxrate");
                    psi.ArgumentList.Add($"{bitrateKbps}k");
                    psi.ArgumentList.Add("-bufsize");
                    psi.ArgumentList.Add($"{Math.Max(bitrateKbps, (int)(bitrateKbps * 1.5))}k");
                }
                else
                {
                    psi.ArgumentList.Add("-rc");
                    psi.ArgumentList.Add("vbr");
                    psi.ArgumentList.Add("-cq");
                    psi.ArgumentList.Add(crf.ToString());
                    psi.ArgumentList.Add("-b:v");
                    psi.ArgumentList.Add("0");
                }
            }
            else if (encoder == "h264_amf")
            {
                psi.ArgumentList.Add("-quality");
                psi.ArgumentList.Add("quality");
                if (bitrateKbps > 0)
                {
                    psi.ArgumentList.Add("-rc");
                    psi.ArgumentList.Add("vbr_peak");
                    psi.ArgumentList.Add("-b:v");
                    psi.ArgumentList.Add($"{bitrateKbps}k");
                    psi.ArgumentList.Add("-maxrate");
                    psi.ArgumentList.Add($"{(int)(bitrateKbps * 1.15)}k");
                }
                else
                {
                    psi.ArgumentList.Add("-rc");
                    psi.ArgumentList.Add("cqp");
                    psi.ArgumentList.Add("-qp_i");
                    psi.ArgumentList.Add(crf.ToString());
                    psi.ArgumentList.Add("-qp_p");
                    psi.ArgumentList.Add(crf.ToString());
                }
            }
            else if (encoder == "h264_qsv")
            {
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("fast");
                if (bitrateKbps > 0)
                {
                    psi.ArgumentList.Add("-b:v");
                    psi.ArgumentList.Add($"{bitrateKbps}k");
                    psi.ArgumentList.Add("-maxrate");
                    psi.ArgumentList.Add($"{(int)(bitrateKbps * 1.15)}k");
                }
                else
                {
                    psi.ArgumentList.Add("-global_quality");
                    psi.ArgumentList.Add(crf.ToString());
                }
            }
            else
            {
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("veryfast");
                psi.ArgumentList.Add("-threads");
                psi.ArgumentList.Add("10");
                psi.ArgumentList.Add("-keyint_min");
                psi.ArgumentList.Add(fps.ToString());
                psi.ArgumentList.Add("-sc_threshold");
                psi.ArgumentList.Add("40");
                psi.ArgumentList.Add("-bf");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-crf");
                psi.ArgumentList.Add(crf.ToString());

                if (bitrateKbps > 0)
                {
                    // VBV-constrained CRF: резкое 60fps видео без раздувания на тёмном фоне,
                    // со строгим верхним порогом битрейта под лимит Telegram.
                    psi.ArgumentList.Add("-maxrate");
                    psi.ArgumentList.Add($"{bitrateKbps}k");
                    psi.ArgumentList.Add("-bufsize");
                    psi.ArgumentList.Add($"{Math.Max(bitrateKbps, (int)(bitrateKbps * 1.5))}k");
                }
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            if (started && !finalized)
                FinishAndMux();

            try { videoFfmpeg?.Dispose(); } catch { }
            try { audioBufferedStream?.Dispose(); } catch { }
            try { audioFileStream?.Dispose(); } catch { }
            try { frameQueue.Dispose(); } catch { }
        }
    }
}
