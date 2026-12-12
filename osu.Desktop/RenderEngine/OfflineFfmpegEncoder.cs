using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;

namespace osu.Desktop.RenderEngine
{
    /// <summary>
    /// Однопроходный высокоскоростной FFmpeg-кодировщик v2:
    /// - Многопоточно конвертирует bottom-up RGBA (из OpenGL PBO) -> top-down YUV420P (BT.709) в C# (в 2.67x меньше трафика по пайпу, без vflip/swscale в FFmpeg).
    /// - Стримит видео (4 МБ буфер) и звук (f32le) одновременно через два Windows Named Pipes в ОДИН процесс FFmpeg.
    /// - Пишет готовый MP4 (+faststart, H.264 High Level 4.2, AAC 192k) за один проход без временных файлов и повторного мукса!
    /// </summary>
    internal sealed class OfflineFfmpegEncoder : IDisposable
    {
        private readonly OfflineRenderOptions options;
        private readonly int width;
        private readonly int height;
        private readonly int rgbaByteSize;
        private readonly int yuvByteSize;
        private readonly int audioFrequency;
        private readonly int audioChannels;
        private readonly bool audioIsFloat;

        private readonly ConcurrentBag<byte[]> freeRgbaBuffers = new ConcurrentBag<byte[]>();
        private readonly ConcurrentBag<byte[]> freeYuvBuffers = new ConcurrentBag<byte[]>();
        private readonly ConcurrentBag<byte[]> freeAudioBuffers = new ConcurrentBag<byte[]>();

        // Очередь задач конвертации сохраняет строгий порядок кадров при параллельной работе на всех ядрах CPU
        private readonly BlockingCollection<Task<byte[]>> pendingVideoTasks = new BlockingCollection<Task<byte[]>>(boundedCapacity: 16);
        private readonly BlockingCollection<(byte[] Buffer, int Count)> pendingAudioChunks = new BlockingCollection<(byte[], int)>(boundedCapacity: 4096);

        private readonly CancellationTokenSource pipeCancelCts = new CancellationTokenSource();
        private NamedPipeServerStream? videoPipe;
        private NamedPipeServerStream? audioPipe;
        private Process? ffmpegProc;
        private Thread? videoWriterThread;
        private Thread? audioWriterThread;

        private readonly StringBuilder ffmpegErr = new StringBuilder();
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
            rgbaByteSize = width * height * 4;
            yuvByteSize = width * height * 3 / 2;
            this.audioFrequency = audioFrequency;
            this.audioChannels = audioChannels;
            this.audioIsFloat = audioIsFloat;

            string dir = Path.GetDirectoryName(options.OutputPath) ?? ".";
            Directory.CreateDirectory(dir);

            for (int i = 0; i < 18; i++)
            {
                freeRgbaBuffers.Add(new byte[rgbaByteSize]);
                freeYuvBuffers.Add(new byte[yuvByteSize]);
            }
        }

        public void Start()
        {
            if (started)
                return;

            started = true;
            SelectedEncoder = chooseBestEncoder(options.Encoder);
            Logger.Log(
                $"OfflineRender v2: starting single-pass FFmpeg '{SelectedEncoder}' preset='{options.Preset}' crf={options.Crf} " +
                $"({width}x{height} @ {options.Fps}fps, vbitrate={options.VideoBitrateKbps}k, abitrate={options.AudioBitrateKbps}k, " +
                $"audio {audioFrequency}Hz {audioChannels}ch {(audioIsFloat ? "f32le" : "s16le")})",
                LoggingTarget.Runtime,
                LogLevel.Important);

            string token = Guid.NewGuid().ToString("N");
            string videoPipeName = $"osu_render_vid_{token}";
            string audioPipeName = $"osu_render_aud_{token}";

            videoPipe = new NamedPipeServerStream(
                videoPipeName,
                PipeDirection.Out,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                4 * 1024 * 1024);

            audioPipe = new NamedPipeServerStream(
                audioPipeName,
                PipeDirection.Out,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                512 * 1024);

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
            };

            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("warning");

            // Input #0: готовый top-down YUV420P (BT.709) — без vflip и без swscale!
            psi.ArgumentList.Add("-thread_queue_size");
            psi.ArgumentList.Add("64");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("rawvideo");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add($"{width}x{height}");
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(options.Fps.ToString());
            psi.ArgumentList.Add("-color_range");
            psi.ArgumentList.Add("tv");
            psi.ArgumentList.Add("-colorspace");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-color_primaries");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-color_trc");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add($@"\\.\pipe\{videoPipeName}");

            // Input #1: синхронный PCM-поток из BASS GlobalMixer
            psi.ArgumentList.Add("-thread_queue_size");
            psi.ArgumentList.Add("1024");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(audioIsFloat ? "f32le" : "s16le");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add(audioFrequency.ToString());
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add(audioChannels.ToString());
            if (audioChannels == 2)
            {
                psi.ArgumentList.Add("-channel_layout");
                psi.ArgumentList.Add("stereo");
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add($@"\\.\pipe\{audioPipeName}");

            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:a:0");

            appendVideoCodecArgs(psi, SelectedEncoder, options.Preset, options.Crf, options.VideoBitrateKbps, options.Fps, width);

            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(options.Fps.ToString());
            psi.ArgumentList.Add("-fps_mode");
            psi.ArgumentList.Add("cfr");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-color_range");
            psi.ArgumentList.Add("tv");
            psi.ArgumentList.Add("-colorspace");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-color_primaries");
            psi.ArgumentList.Add("bt709");
            psi.ArgumentList.Add("-color_trc");
            psi.ArgumentList.Add("bt709");

            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a");
            psi.ArgumentList.Add($"{options.AudioBitrateKbps}k");
            psi.ArgumentList.Add("-shortest");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(options.OutputPath);

            ffmpegProc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить процесс FFmpeg.");
            ffmpegProc.EnableRaisingEvents = true;
            ffmpegProc.Exited += (_, _) =>
            {
                try { pipeCancelCts.Cancel(); } catch { }
            };
            ffmpegProc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (ffmpegErr)
                        ffmpegErr.AppendLine(e.Data);
                }
            };
            ffmpegProc.BeginErrorReadLine();

            videoWriterThread = new Thread(writeVideoLoop)
            {
                Name = "OfflineRender-VideoPipe",
                IsBackground = true,
            };
            audioWriterThread = new Thread(writeAudioLoop)
            {
                Name = "OfflineRender-AudioPipe",
                IsBackground = true,
            };
            videoWriterThread.Start();
            audioWriterThread.Start();
            wallClock.Start();
        }

        public byte[] RentFrameBuffer()
            => freeRgbaBuffers.TryTake(out byte[]? buf) ? buf : new byte[rgbaByteSize];

        private byte[] rentYuvBuffer()
            => freeYuvBuffers.TryTake(out byte[]? buf) ? buf : new byte[yuvByteSize];

        public void SubmitVideoFrame(byte[] rgbaBuffer)
        {
            if (!started || finalized || disposed)
            {
                freeRgbaBuffers.Add(rgbaBuffer);
                return;
            }

            try
            {
                // Параллельная конвертация bottom-up RGBA -> top-down YUV420P (BT.709) на пуле потоков CPU
                Task<byte[]> convTask = Task.Run(() => convertRgbaToYuv420pAndRelease(rgbaBuffer));
                pendingVideoTasks.Add(convTask);
                VideoFramesWritten++;
            }
            catch
            {
                freeRgbaBuffers.Add(rgbaBuffer);
            }
        }

        public void WriteAudioBytes(byte[] buffer, int count)
        {
            if (!started || finalized || disposed || count <= 0)
                return;

            byte[] chunk = freeAudioBuffers.TryTake(out byte[]? rented) && rented.Length >= count
                ? rented
                : new byte[count];
            Buffer.BlockCopy(buffer, 0, chunk, 0, count);

            try
            {
                pendingAudioChunks.Add((chunk, count));
                AudioBytesWritten += count;
            }
            catch
            {
                freeAudioBuffers.Add(chunk);
            }
        }

        private unsafe byte[] convertRgbaToYuv420pAndRelease(byte[] rgba)
        {
            byte[] yuv = rentYuvBuffer();
            try
            {
                int w = width;
                int h = height;
                int stride = w * 4;
                int uvWidth = w >> 1;
                int yPlaneSize = w * h;
                int uPlaneOffset = yPlaneSize;
                int vPlaneOffset = yPlaneSize + (yPlaneSize >> 2);

                fixed (byte* srcBase = rgba)
                fixed (byte* dstBase = yuv)
                {
                    byte* yDstBase = dstBase;
                    byte* uDstBase = dstBase + uPlaneOffset;
                    byte* vDstBase = dstBase + vPlaneOffset;

                    // Обрабатываем пары строк (2x2 блоки), читая OpenGL-буфер снизу вверх (встроенный vflip!)
                    for (int y = 0; y < h; y += 2)
                    {
                        byte* srcRow0 = srcBase + (h - 1 - y) * stride;
                        byte* srcRow1 = srcBase + (h - 2 - y) * stride;
                        byte* yRow0 = yDstBase + y * w;
                        byte* yRow1 = yDstBase + (y + 1) * w;
                        int uvRowOff = (y >> 1) * uvWidth;
                        byte* uRow = uDstBase + uvRowOff;
                        byte* vRow = vDstBase + uvRowOff;

                        for (int x = 0, uvX = 0; x < w; x += 2, uvX++)
                        {
                            int o0 = x * 4;
                            int r00 = srcRow0[o0];
                            int g00 = srcRow0[o0 + 1];
                            int b00 = srcRow0[o0 + 2];

                            int r01 = srcRow0[o0 + 4];
                            int g01 = srcRow0[o0 + 5];
                            int b01 = srcRow0[o0 + 6];

                            int r10 = srcRow1[o0];
                            int g10 = srcRow1[o0 + 1];
                            int b10 = srcRow1[o0 + 2];

                            int r11 = srcRow1[o0 + 4];
                            int g11 = srcRow1[o0 + 5];
                            int b11 = srcRow1[o0 + 6];

                            // Точные целочисленные коэффициенты ITU-R BT.709 (limited range Y:[16..235], UV:[16..240])
                            yRow0[x] = (byte)(((187 * r00 + 629 * g00 + 63 * b00 + 512) >> 10) + 16);
                            yRow0[x + 1] = (byte)(((187 * r01 + 629 * g01 + 63 * b01 + 512) >> 10) + 16);
                            yRow1[x] = (byte)(((187 * r10 + 629 * g10 + 63 * b10 + 512) >> 10) + 16);
                            yRow1[x + 1] = (byte)(((187 * r11 + 629 * g11 + 63 * b11 + 512) >> 10) + 16);

                            int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
                            int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
                            int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;

                            uRow[uvX] = (byte)(((-103 * rAvg - 347 * gAvg + 450 * bAvg + 512) >> 10) + 128);
                            vRow[uvX] = (byte)(((450 * rAvg - 409 * gAvg - 41 * bAvg + 512) >> 10) + 128);
                        }
                    }
                }
            }
            finally
            {
                freeRgbaBuffers.Add(rgba);
            }

            return yuv;
        }

        private void writeVideoLoop()
        {
            try
            {
                videoPipe!.WaitForConnectionAsync(pipeCancelCts.Token).GetAwaiter().GetResult();

                foreach (Task<byte[]> task in pendingVideoTasks.GetConsumingEnumerable())
                {
                    byte[] yuv = task.GetAwaiter().GetResult();
                    try
                    {
                        videoPipe.Write(yuv, 0, yuvByteSize);
                    }
                    finally
                    {
                        freeYuvBuffers.Add(yuv);
                    }
                }

                videoPipe.Flush();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LastError ??= $"Video pipe error: {ex.Message}";
                Logger.Error(ex, "OfflineRender video writer failed");
            }
            finally
            {
                try { videoPipe?.Dispose(); } catch { }
            }
        }

        private void writeAudioLoop()
        {
            try
            {
                audioPipe!.WaitForConnectionAsync(pipeCancelCts.Token).GetAwaiter().GetResult();

                foreach (var (chunk, count) in pendingAudioChunks.GetConsumingEnumerable())
                {
                    try
                    {
                        audioPipe.Write(chunk, 0, count);
                    }
                    finally
                    {
                        freeAudioBuffers.Add(chunk);
                    }
                }

                audioPipe.Flush();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LastError ??= $"Audio pipe error: {ex.Message}";
                Logger.Error(ex, "OfflineRender audio writer failed");
            }
            finally
            {
                try { audioPipe?.Dispose(); } catch { }
            }
        }

        public bool FinishAndMux()
        {
            if (!started || finalized)
                return false;

            finalized = true;

            try
            {
                pendingVideoTasks.CompleteAdding();
                pendingAudioChunks.CompleteAdding();

                videoWriterThread?.Join(TimeSpan.FromSeconds(45));
                audioWriterThread?.Join(TimeSpan.FromSeconds(30));

                if (ffmpegProc != null)
                {
                    if (!ffmpegProc.WaitForExit(60000))
                    {
                        try { pipeCancelCts.Cancel(); } catch { }
                        try { ffmpegProc.Kill(true); } catch { }
                        LastError = "FFmpeg encode timed out.";
                        return false;
                    }

                    if (ffmpegProc.ExitCode != 0 || !File.Exists(options.OutputPath))
                    {
                        string errTail;
                        lock (ffmpegErr)
                            errTail = ffmpegErr.ToString();
                        LastError = $"FFmpeg encode failed (code {ffmpegProc.ExitCode}): {errTail}";
                        Logger.Log(LastError, LoggingTarget.Runtime, LogLevel.Error);
                        return false;
                    }
                }

                wallClock.Stop();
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
                wallClock.Stop();
                try { pipeCancelCts.Cancel(); } catch { }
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
                // По умолчанию libx264: на битрейтах под Telegram (1-5 Мбит/с) и тёмных фонах с Dim < 100%
                // в 2-3x чётче аппаратного h264_amf без мыла и квадратов, при 3.5-4.5x realtime на CPU.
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

        private static void appendVideoCodecArgs(ProcessStartInfo psi, string encoder, string preset, int crf, int bitrateKbps, int fps, int width)
        {
            int gop = Math.Max(30, fps * 2);

            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add(encoder);
            psi.ArgumentList.Add("-profile:v");
            psi.ArgumentList.Add("high");
            psi.ArgumentList.Add("-level:v");
            psi.ArgumentList.Add(width > 1280 ? "4.2" : "4.1");
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add(gop.ToString());

            if (encoder == "h264_nvenc")
            {
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("p4");
                psi.ArgumentList.Add("-bf");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-rc");
                psi.ArgumentList.Add("vbr");
                psi.ArgumentList.Add("-cq");
                psi.ArgumentList.Add(crf.ToString());
                psi.ArgumentList.Add("-b:v");
                psi.ArgumentList.Add("0");
                if (bitrateKbps > 0)
                {
                    psi.ArgumentList.Add("-maxrate");
                    psi.ArgumentList.Add($"{bitrateKbps}k");
                    psi.ArgumentList.Add("-bufsize");
                    psi.ArgumentList.Add($"{Math.Max(bitrateKbps, (int)(bitrateKbps * 1.5))}k");
                }
            }
            else if (encoder == "h264_amf")
            {
                // Чисто аппаратный профиль качества AMF (без медленного ONNX preanalysis):
                // B-кадры + Reference B-frames + VBAQ для идеально гладкого тёмного фона и резких кругов.
                psi.ArgumentList.Add("-quality");
                psi.ArgumentList.Add(preset == "speed" ? "speed" : "quality");
                psi.ArgumentList.Add("-vbaq");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-bf");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-max_b_frames");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-bf_ref");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-async_depth");
                psi.ArgumentList.Add("16");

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
                string x264Preset = preset is "ultrafast" or "superfast" or "veryfast" or "faster" or "fast" or "medium" or "slow"
                    ? preset
                    : "medium";

                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add(x264Preset);
                psi.ArgumentList.Add("-threads");
                psi.ArgumentList.Add("0"); // Используем все логические потоки CPU
                psi.ArgumentList.Add("-keyint_min");
                psi.ArgumentList.Add(fps.ToString());
                psi.ArgumentList.Add("-sc_threshold");
                psi.ArgumentList.Add("40");
                psi.ArgumentList.Add("-bf");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-crf");
                psi.ArgumentList.Add(crf.ToString());
                // Preset medium (subme=7, trellis=1, refs=3, rc-lookahead=40, mbtree=1) + aq-mode=2:
                // максимально стабильный битрейт на 720p60 с гладкими тёмными фонами и резкими кругами без квадратов.
                psi.ArgumentList.Add("-x264-params");
                psi.ArgumentList.Add("aq-mode=2:aq-strength=1.0");

                if (bitrateKbps > 0)
                {
                    psi.ArgumentList.Add("-maxrate");
                    psi.ArgumentList.Add($"{bitrateKbps}k");
                    psi.ArgumentList.Add("-bufsize");
                    psi.ArgumentList.Add($"{bitrateKbps * 3}k");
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

            try { pipeCancelCts.Cancel(); } catch { }
            try { ffmpegProc?.Dispose(); } catch { }
            try { videoPipe?.Dispose(); } catch { }
            try { audioPipe?.Dispose(); } catch { }
            try { pendingVideoTasks.Dispose(); } catch { }
            try { pendingAudioChunks.Dispose(); } catch { }
            try { pipeCancelCts.Dispose(); } catch { }
        }
    }
}
