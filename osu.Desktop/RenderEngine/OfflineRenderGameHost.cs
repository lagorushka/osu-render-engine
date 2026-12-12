using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ManagedBass;
using ManagedBass.Mix;
using ManagedBass.Wasapi;
using osu.Framework;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;
using osu.Framework.Timing;
using osu.Game;
using osuTK.Graphics.ES30;

namespace osu.Desktop.RenderEngine
{
    /// <summary>
    /// Изолированный оффлайн-хост osu!lazer (v2 — асинхронный PBO-захват + однопроходный FFmpeg):
    /// - Работает в SingleThread с детерминированными виртуальными часами (шаг ровно 1/fps сек).
    /// - Останавливает живой BassWasapi и снимает ровно (sampleRate / fps) сэмплов напрямую из GlobalMixerHandle.
    /// - Читает готовые кадры с OpenGL backbuffer через тройную буферизацию PBO (GL_PIXEL_PACK_BUFFER) без GPU-столла.
    /// - Убирает окно позади всех остальных окон без захвата фокуса и не ждёт DWM SwapBuffers.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class OfflineRenderGameHost : DesktopGameHost
    {
        private const int pbo_count = 3;

        private readonly OfflineRenderOptions options;
        private readonly double frameDurationMs;

        private readonly ManualClock manualClock = new ManualClock { IsRunning = true, Rate = 1 };
        private readonly FramedClock customClock;

        private FieldInfo? audioThreadGlobalMixerField;
        private Bindable<int?>? globalMixerBindable;
        private Action? runAudioSingleFrame;
        private Action? makeUpdateThreadCurrent;
        private int hijackedMixerHandle;
        private int audioFrequency = 48000;
        private int audioChannels = 2;
        private bool audioIsFloat = true;
        private double audioSampleAccumulator;
        private byte[] audioScratchBuffer = Array.Empty<byte>();
        private int fallbackInitCounter;

        private OfflineFfmpegEncoder? encoder;
        private bool windowPushedToBack;
        private int startupIdleTicks;
        private int startupSwapsDone;

        // Легковесные счётчики профилирования стадий кадра (логируются один раз в конце рендера)
        private long profUpdateTicks;
        private long profAudioTicks;
        private long profDrawTicks;
        private long profPboKickTicks;
        private long profPboMapCopyTicks;
        private long profSubmitTicks;
        private long profFrames;
        private long drawStartStamp;

        // Кольцо из 3 OpenGL PBO для полностью асинхронного чтения backbuffer без GPU-столла
        private int[]? pbos;
        private int pboWidth;
        private int pboHeight;
        private int pboFrameBytes;
        private int pboWriteIndex;
        private int pboQueuedFrames;
        private bool pboDisabled;

        public override IEnumerable<string> UserStoragePaths => new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        };

        protected override IFrameBasedClock SceneGraphClock => customClock;

        public OfflineRenderGameHost(string gameName, HostOptions hostOptions, OfflineRenderOptions options)
            : base(gameName, hostOptions)
        {
            this.options = options;
            frameDurationMs = 1000.0 / options.Fps;
            customClock = new FramedClock(manualClock, processSource: false);

            OsuGame.OfflineRenderClock = manualClock;
        }

        protected override IWindow CreateWindow(GraphicsSurfaceType preferredSurface)
        {
            string typeName = FrameworkEnvironment.UseSDL3
                ? "osu.Framework.Platform.Windows.SDL3WindowsWindow"
                : "osu.Framework.Platform.Windows.SDL2WindowsWindow";

            var windowType = typeof(DesktopGameHost).Assembly.GetType(typeName)
                             ?? throw new InvalidOperationException($"Не найден тип окна {typeName}.");

            return (IWindow)(Activator.CreateInstance(
                windowType,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new object[] { preferredSurface, Options.FriendlyGameName },
                null) ?? throw new InvalidOperationException($"Не удалось создать окно {typeName}."));
        }

        protected override void SetupConfig(IDictionary<FrameworkSetting, object> defaultOverrides)
        {
            defaultOverrides[FrameworkSetting.ExecutionMode] = ExecutionMode.SingleThread;
            defaultOverrides[FrameworkSetting.FrameSync] = FrameSync.Unlimited;
            defaultOverrides[FrameworkSetting.WindowMode] = WindowMode.Windowed;
            defaultOverrides[FrameworkSetting.WindowedSize] = new Size(options.Width, options.Height);
            defaultOverrides[FrameworkSetting.AudioUseExperimentalWasapi] = true;

            base.SetupConfig(defaultOverrides);

            AllowBenchmarkUnlimitedFrames = true;
            Config.SetValue(FrameworkSetting.ExecutionMode, ExecutionMode.SingleThread);
            Config.SetValue(FrameworkSetting.FrameSync, FrameSync.Unlimited);
            Config.SetValue(FrameworkSetting.WindowMode, WindowMode.Windowed);
            Config.SetValue(FrameworkSetting.WindowedSize, new Size(options.Width, options.Height));
            // Не кладём Renderer в defaultOverrides, чтобы Bindable.IsDefault == false и ChooseAndSetupRenderer
            // гарантированно выбрал OpenGL (для асинхронного PBO GL.ReadPixels).
            Config.SetValue(FrameworkSetting.Renderer, RendererType.OpenGL);
            Config.SetValue(FrameworkSetting.AudioUseExperimentalWasapi, true);
        }

        private void disableAllThrottling()
        {
            MaximumUpdateHz = 0;
            MaximumDrawHz = 0;
            MaximumInactiveHz = 0;

            foreach (var thread in Threads)
            {
                if (thread.Clock != null)
                {
                    thread.Clock.Throttling = false;
                    thread.Clock.MaximumUpdateHz = 0;
                }
            }
        }

        protected override void SetupForRun()
        {
            base.SetupForRun();

            MaximumUpdateHz = 0;
            MaximumDrawHz = 0;
            MaximumInactiveHz = 0;

            try
            {
                var prop = typeof(DebugUtils).GetProperty("RealtimeClock", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                prop?.SetValue(null, manualClock);
            }
            catch (Exception ex)
            {
                Logger.Log($"OfflineRender: could not set DebugUtils.RealtimeClock: {ex.Message}", LoggingTarget.Runtime);
            }

            audioThreadGlobalMixerField = AudioThread.GetType().GetField("globalMixerHandle", BindingFlags.NonPublic | BindingFlags.Instance);
            globalMixerBindable = audioThreadGlobalMixerField?.GetValue(AudioThread) as Bindable<int?>;

            var runSingleFrameMethod = typeof(GameThread).GetMethod("RunSingleFrame", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (runSingleFrameMethod != null)
                runAudioSingleFrame = (Action)Delegate.CreateDelegate(typeof(Action), AudioThread, runSingleFrameMethod);

            var makeCurrentMethod = typeof(GameThread).GetMethod("MakeCurrent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (makeCurrentMethod != null)
                makeUpdateThreadCurrent = (Action)Delegate.CreateDelegate(typeof(Action), UpdateThread, makeCurrentMethod);
        }

        protected override void UpdateFrame()
        {
            if (startupIdleTicks < 10 || MaximumUpdateHz != 0 || MaximumInactiveHz != 0)
                disableAllThrottling();

            if (!windowPushedToBack)
                tryPushWindowToBack();

            ensureOfflineAudioMixer();

            if (!OsuGame.OfflineRecordingActive)
                startupIdleTicks++;

            // Шагаем виртуальные часы ровно на 1 кадр (1000 / fps мс)
            manualClock.CurrentTime += frameDurationMs;
            customClock.ProcessFrame();

            bool rec = OsuGame.OfflineRecordingActive;
            long t0 = rec ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            // Выполняем полное обновление игровой логики на текущем виртуальном кадре
            base.UpdateFrame();

            long t1 = rec ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            // Сбрасываем очередь AudioThread, чтобы все хитсаунды/старт/скип трека,
            // вызванные на этом кадре, сразу попали в BassMix до снятия аудио-среза кадра
            runAudioSingleFrame?.Invoke();

            // Забираем ровно (audioFrequency / fps) сэмплов из GlobalMixerHandle
            pullOfflineAudioFrame(recordToEncoder: OsuGame.OfflineRecordingActive);

            // Обновляем TrackBass.CurrentTime сразу после декодирования среза,
            // чтобы следующий кадр видел точное новое положение трека
            runAudioSingleFrame?.Invoke();

            // Возвращаем контекст потока UpdateThread для корректной работы ThreadSafety
            makeUpdateThreadCurrent?.Invoke();

            if (rec)
            {
                long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                profUpdateTicks += t1 - t0;
                profAudioTicks += t2 - t1;
                drawStartStamp = t2;
            }
        }

        protected override void Swap()
        {
            if (OsuGame.OfflineRecordingActive)
            {
                long tDrawEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                if (drawStartStamp != 0)
                    profDrawTicks += tDrawEnd - drawStartStamp;
                profFrames++;

                captureOpenGLBackbuffer();
                // На OpenGL с PBO не ждём DWM SwapBuffers и не делаем лишний синхронный GL.Flush на каждом кадре
                if (ResolvedRenderer == RendererType.OpenGL)
                    return;
            }
            else if (ResolvedRenderer == RendererType.OpenGL && startupSwapsDone >= 2)
            {
                // Во время загрузки карты/скина до начала записи тоже не тратим время на ожидание DWM SwapBuffers
                return;
            }
            else
            {
                startupSwapsDone++;
            }

            base.Swap();
        }

        protected override void OnExited()
        {
            try
            {
                drainAndDisposePbos();
                encoder?.FinishAndMux();
                if (profFrames > 0)
                {
                    double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    Logger.Log(
                        $"OfflineRender PROFILE ({profFrames} frames): " +
                        $"update={profUpdateTicks * toMs / profFrames:F3}ms, " +
                        $"audio={profAudioTicks * toMs / profFrames:F3}ms, " +
                        $"draw={profDrawTicks * toMs / profFrames:F3}ms, " +
                        $"pboKick={profPboKickTicks * toMs / profFrames:F3}ms, " +
                        $"pboMapCopy={profPboMapCopyTicks * toMs / profFrames:F3}ms, " +
                        $"submit={profSubmitTicks * toMs / profFrames:F3}ms",
                        LoggingTarget.Runtime,
                        LogLevel.Important);
                }
            }
            finally
            {
                encoder?.Dispose();
                encoder = null;
                OsuGame.OfflineRenderClock = null;
                base.OnExited();
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            try
            {
                encoder?.Dispose();
                encoder = null;
            }
            catch
            {
            }

            OsuGame.OfflineRenderClock = null;
            base.Dispose(isDisposing);
        }

        private void ensureOfflineAudioMixer()
        {
            if (globalMixerBindable == null && audioThreadGlobalMixerField != null)
                globalMixerBindable = audioThreadGlobalMixerField.GetValue(AudioThread) as Bindable<int?>;

            if (globalMixerBindable == null)
                return;

            int? currentHandle = globalMixerBindable.Value;

            if (currentHandle.HasValue && currentHandle.Value != 0)
            {
                if (currentHandle.Value != hijackedMixerHandle)
                {
                    hijackedMixerHandle = currentHandle.Value;
                    try
                    {
                        // Останавливаем живой вывод BassWasapi — звук не идёт на колонки,
                        // и никто кроме нашего цикла не читает сэмплы из GlobalMixerHandle
                        BassWasapi.Stop(true);
                    }
                    catch
                    {
                    }

                    if (Bass.ChannelGetInfo(hijackedMixerHandle, out ChannelInfo info))
                    {
                        audioFrequency = info.Frequency > 0 ? info.Frequency : 48000;
                        audioChannels = info.Channels > 0 ? info.Channels : 2;
                        audioIsFloat = info.Flags.HasFlag(BassFlags.Float);
                    }

                    Logger.Log(
                        $"OfflineRender: hijacked BASS GlobalMixer handle={hijackedMixerHandle} ({audioFrequency}Hz, {audioChannels}ch, float={audioIsFloat})",
                        LoggingTarget.Runtime,
                        LogLevel.Important);
                }
                return;
            }

            // Фолбэк: если на ПК нет активного WASAPI-устройства, поднимаем BASS No-Sound decode-миксер
            if (hijackedMixerHandle == 0 && ++fallbackInitCounter == 30)
            {
                try
                {
                    Bass.Init(0, 48000, DeviceInitFlags.Default);
                    int offlineMixer = BassMix.CreateMixerStream(48000, 2, BassFlags.Decode | BassFlags.Float | BassFlags.MixerNonStop);
                    if (offlineMixer != 0)
                    {
                        audioFrequency = 48000;
                        audioChannels = 2;
                        audioIsFloat = true;
                        hijackedMixerHandle = offlineMixer;
                        globalMixerBindable.Value = offlineMixer;
                        Logger.Log($"OfflineRender: created fallback BASS No-Sound decode mixer handle={offlineMixer}", LoggingTarget.Runtime, LogLevel.Important);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "OfflineRender: fallback BASS mixer init failed");
                }
            }
        }

        private void pullOfflineAudioFrame(bool recordToEncoder)
        {
            if (hijackedMixerHandle == 0)
                return;

            double exactSamples = audioFrequency / (double)options.Fps + audioSampleAccumulator;
            int samplesThisFrame = (int)Math.Floor(exactSamples);
            audioSampleAccumulator = exactSamples - samplesThisFrame;

            int bytesPerSample = audioIsFloat ? 4 : 2;
            int bytesToPull = samplesThisFrame * audioChannels * bytesPerSample;
            if (bytesToPull <= 0)
                return;

            if (audioScratchBuffer.Length < bytesToPull)
                audioScratchBuffer = new byte[bytesToPull];

            int got = Bass.ChannelGetData(hijackedMixerHandle, audioScratchBuffer, bytesToPull);
            if (got < 0)
            {
                Array.Clear(audioScratchBuffer, 0, bytesToPull);
            }
            else if (got < bytesToPull)
            {
                Array.Clear(audioScratchBuffer, got, bytesToPull - got);
            }

            if (recordToEncoder)
            {
                ensureEncoderStarted();
                encoder?.WriteAudioBytes(audioScratchBuffer, bytesToPull);
            }
        }

        private void ensureEncoderStarted()
        {
            if (encoder != null)
                return;

            Size drawableSize = Window?.ClientSize ?? new Size(options.Width, options.Height);
            int w = Math.Max(2, drawableSize.Width & ~1);
            int h = Math.Max(2, drawableSize.Height & ~1);

            encoder = new OfflineFfmpegEncoder(options, w, h, audioFrequency, audioChannels, audioIsFloat);
            encoder.Start();
        }

        private bool ensurePbos(int w, int h)
        {
            if (pboDisabled)
                return false;

            if (pbos != null && pboWidth == w && pboHeight == h)
                return true;

            drainAndDisposePbos();

            try
            {
                int bytes = w * h * 4;
                int[] created = new int[pbo_count];
                GL.GenBuffers(pbo_count, created);
                for (int i = 0; i < pbo_count; i++)
                {
                    if (created[i] == 0)
                    {
                        pboDisabled = true;
                        GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                        return false;
                    }
                    GL.BindBuffer(BufferTarget.PixelPackBuffer, created[i]);
                    GL.BufferData(BufferTarget.PixelPackBuffer, bytes, IntPtr.Zero, BufferUsageHint.StreamRead);
                }
                GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);

                pbos = created;
                pboWidth = w;
                pboHeight = h;
                pboFrameBytes = bytes;
                pboWriteIndex = 0;
                pboQueuedFrames = 0;
                Logger.Log($"OfflineRender: initialized {pbo_count}x async OpenGL PBOs ({w}x{h}, {bytes / 1024} KB each)", LoggingTarget.Runtime, LogLevel.Important);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log($"OfflineRender: PBO init failed, falling back to sync ReadPixels: {ex.Message}", LoggingTarget.Runtime);
                pboDisabled = true;
                try { GL.BindBuffer(BufferTarget.PixelPackBuffer, 0); } catch { }
                return false;
            }
        }

        private unsafe void readbackPboSlot(int slotIndex)
        {
            if (pbos == null || encoder == null)
                return;

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            GL.BindBuffer(BufferTarget.PixelPackBuffer, pbos[slotIndex]);
            IntPtr mapped = GL.MapBufferRange(BufferTarget.PixelPackBuffer, IntPtr.Zero, pboFrameBytes, BufferAccessMask.MapReadBit);
            if (mapped != IntPtr.Zero)
            {
                byte[] buf = encoder.RentFrameBuffer();
                if (buf.Length < pboFrameBytes)
                    buf = new byte[pboFrameBytes];

                fixed (byte* dst = buf)
                    System.Buffer.MemoryCopy((void*)mapped, dst, buf.Length, pboFrameBytes);

                GL.UnmapBuffer(BufferTarget.PixelPackBuffer);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                profPboMapCopyTicks += t1 - t0;

                encoder.SubmitVideoFrame(buf);
                profSubmitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t1;
            }
        }

        private void drainAndDisposePbos()
        {
            if (pbos == null)
                return;

            try
            {
                if (encoder != null && pboQueuedFrames > 0)
                {
                    int remaining = Math.Min(pboQueuedFrames, pbo_count - 1);
                    int startIdx = (pboWriteIndex - remaining + pbo_count) % pbo_count;
                    for (int i = 0; i < remaining; i++)
                        readbackPboSlot((startIdx + i) % pbo_count);
                }
                GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                GL.DeleteBuffers(pbos.Length, pbos);
            }
            catch
            {
            }
            finally
            {
                pbos = null;
                pboQueuedFrames = 0;
                pboWriteIndex = 0;
            }
        }

        private void captureOpenGLBackbuffer()
        {
            ensureEncoderStarted();
            if (encoder == null)
                return;

            Size drawableSize = Window?.ClientSize ?? new Size(options.Width, options.Height);
            int w = Math.Max(2, drawableSize.Width & ~1);
            int h = Math.Max(2, drawableSize.Height & ~1);

            if (ensurePbos(w, h) && pbos != null)
            {
                long tk0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // 1. Асинхронно запускаем DMA-копирование текущего backbuffer в pbos[pboWriteIndex] (возвращается мгновенно!)
                GL.BindBuffer(BufferTarget.PixelPackBuffer, pbos[pboWriteIndex]);
                GL.ReadPixels(0, 0, w, h, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
                profPboKickTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tk0;

                pboWriteIndex = (pboWriteIndex + 1) % pbo_count;
                pboQueuedFrames++;

                // 2. Когда кольцо заполнилось (кадр N-2 уже гарантированно на RAM-стороне) — читаем без GPU-столла!
                if (pboQueuedFrames >= pbo_count)
                {
                    // Следующий слот для перезаписи и есть самый старый готовый кадр (N - (pbo_count - 1))
                    readbackPboSlot(pboWriteIndex);
                }

                GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                return;
            }

            // Фолбэк на синхронный ReadPixels, если драйвер не поддержал PBO
            byte[] buf = encoder.RentFrameBuffer();
            if (buf.Length < w * h * 4)
                buf = new byte[w * h * 4];

            GL.ReadPixels(0, 0, w, h, PixelFormat.Rgba, PixelType.UnsignedByte, buf);
            encoder.SubmitVideoFrame(buf);
        }

        private void tryPushWindowToBack()
        {
            try
            {
                IntPtr hwnd = FindWindowW(null, "osu-bot-render");
                if (hwnd == IntPtr.Zero && Window != null)
                    hwnd = FindWindowW(null, Window.Title);

                if (hwnd != IntPtr.Zero)
                {
                    int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
                    if ((exStyle & WS_EX_NOACTIVATE) == 0)
                        SetWindowLongW(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE);

                    SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    windowPushedToBack = true;
                }
            }
            catch
            {
            }
        }

        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    }
}
