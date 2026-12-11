using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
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
    /// Изолированный оффлайн-хост osu!lazer (в духе danser):
    /// - Работает в SingleThread с детерминированными виртуальными часами (шаг ровно 1/fps сек без ожидания реального времени).
    /// - Останавливает живой BassWasapi и забирает ровно (sampleRate / fps) сэмплов напрямую из GlobalMixerHandle на каждом кадре.
    /// - Читает готовые кадры напрямую с OpenGL backbuffer через GL.ReadPixels в OfflineFfmpegEncoder.
    /// - Убирает окно позади всех остальных окон без захвата фокуса.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class OfflineRenderGameHost : DesktopGameHost
    {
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
            // гарантированно выбрал OpenGL (для быстрого GL.ReadPixels с нулевой аллокацией).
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

            // Выполняем полное обновление игровой логики на текущем виртуальном кадре
            base.UpdateFrame();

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
        }

        protected override void Swap()
        {
            if (OsuGame.OfflineRecordingActive)
            {
                captureOpenGLBackbuffer();
                // На OpenGL не нужно ждать DWM SwapBuffers во время оффлайн-рендера
                if (ResolvedRenderer == RendererType.OpenGL)
                {
                    GL.Flush();
                    return;
                }
            }

            base.Swap();
        }

        protected override void OnExited()
        {
            try
            {
                encoder?.FinishAndMux();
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
                        // Останавливаем живой вывод BassWasapi — звук не идёт ни на колонки, ни в VB-Cable,
                        // и никто кроме нашего цикла не читает сэмплы из GlobalMixerHandle!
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

            // Фолбэк: если на ПК вообще нет активного WASAPI-устройства, после нескольких тиков
            // поднимаем BASS на виртуальном устройстве 0 (No Sound) и создаём decode-миксер сами.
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
                got = bytesToPull;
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

        private void captureOpenGLBackbuffer()
        {
            ensureEncoderStarted();
            if (encoder == null)
                return;

            Size drawableSize = Window?.ClientSize ?? new Size(options.Width, options.Height);
            int w = Math.Max(2, drawableSize.Width & ~1);
            int h = Math.Max(2, drawableSize.Height & ~1);

            byte[] buf = encoder.RentFrameBuffer();
            if (buf.Length < w * h * 4)
                buf = new byte[w * h * 4];

            // Читаем напрямую из OpenGL backbuffer (быстро, ~0.5 мс, без перекрытия чужими окнами!)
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
