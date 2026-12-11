using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ChatGptWake
{
    static class Program
    {
        private const string MutexName = @"Local\ChatGPTWakeWord";

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Contains("--check")) return RunChecks(args.Contains("--check-recording"));
            bool firstInstance;
            using (var single = new System.Threading.Mutex(true, MutexName, out firstInstance))
            {
                if (!firstInstance) return 0;
                Application.EnableVisualStyles();
                using (var app = new WakeTray())
                {
                    if (args.Contains("--enable-startup")) app.SetStartup(true);
                    Application.Run(app);
                }
            }
            return 0;
        }

        private static int RunChecks(bool checkRecording)
        {
            var results = new System.Collections.Generic.List<string>();
            int failed = 0;
            Action<string, Action> check = (name, action) =>
            {
                try { action(); results.Add("PASS " + name); }
                catch (Exception ex) { failed++; results.Add("FAIL " + name + " — " + ex.Message); }
            };
            check("Mandarin wake grammar and microphone", () =>
            {
                using (var engine = WakeTray.CreateRecognizer())
                using (var sample = new System.Threading.ManualResetEvent(false))
                {
                    engine.AudioLevelUpdated += (sender, args) => sample.Set();
                    engine.SetInputToDefaultAudioDevice();
                    engine.RecognizeAsync(RecognizeMode.Multiple);
                    if (!sample.WaitOne(5000)) throw new InvalidOperationException("No microphone samples arrived.");
                    engine.RecognizeAsyncCancel();
                }
            });
            check("Default microphone meter", () =>
            {
                using (var meter = new MicrophoneMeter()) meter.Peak();
                var input = MicrophoneMeter.DefaultInputName();
                results.Add("INPUT " + input);
                if (WakeTray.IsStereoMix(input))
                    throw new InvalidOperationException("Stereo Mix captures computer playback. Select a microphone.");
            });
            check("Recognize two repetitions at normal and faster speaking rates", () =>
            {
                using (var synth = new System.Speech.Synthesis.SpeechSynthesizer())
                {
                    synth.SelectVoice("Microsoft Huihui Desktop");
                    foreach (int rate in new[] { 0, 3 })
                    {
                        synth.Rate = rate;
                        if (!Recognizes(synth, WakeTray.Phrase))
                            throw new InvalidOperationException("The Mandarin recognizer rejected the wake phrase.");
                    }
                    if (Recognizes(synth, "小智") || Recognizes(synth, "你好世界"))
                        throw new InvalidOperationException("The Mandarin recognizer accepted an incorrect wake phrase.");
                }
            });
            check("Live desktop Dictate and empty composer", () =>
            {
                var ui = new ChatUi();
                var window = ChatUi.Windows().FirstOrDefault();
                if (window == IntPtr.Zero) throw new InvalidOperationException("Open ChatGPT first.");
                Composer view = null;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    view = ui.Read(window);
                    if (view.CanStart) break;
                    System.Threading.Thread.Sleep(300);
                }
                if (!view.CanStart)
                    throw new InvalidOperationException(string.Format(
                        "Dictate={0}, Send={1}, editor readable={2}, editor empty={3}.",
                        view.Dictate != null, view.Send != null, view.Text != null,
                        string.IsNullOrWhiteSpace(view.Text)));
            });
            if (checkRecording)
            {
                check("Open and cancel native Dictate without sending a message", () =>
                {
                    var ui = new ChatUi();
                    var window = ChatUi.Windows().First();
                    var before = ui.Read(window);
                    if (!before.CanStart) throw new InvalidOperationException("The composer must be empty.");
                    ChatUi.Invoke(before.Dictate);
                    var during = new Composer();
                    try
                    {
                        for (int attempt = 0; attempt < 12; attempt++)
                        {
                            System.Threading.Thread.Sleep(250);
                            during = ui.Read(window);
                            if (during.Stop != null && during.Cancel != null) break;
                        }
                        if (during.Stop == null || during.Cancel == null || during.ThreadName != before.ThreadName)
                            throw new InvalidOperationException("Could not verify the native recording controls and thread.");
                    }
                    finally
                    {
                        if (during.Cancel != null) ChatUi.Invoke(during.Cancel);
                    }
                    System.Threading.Thread.Sleep(350);
                    if (!ui.Read(window).CanStart) throw new InvalidOperationException("Composer did not return to idle.");
                });
            }
            System.IO.File.WriteAllLines(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "check-results.txt"), results);
            return failed == 0 ? 0 : 1;
        }

        private static bool Recognizes(System.Speech.Synthesis.SpeechSynthesizer synth, string phrase)
        {
            using (var engine = WakeTray.CreateRecognizer())
            using (var wave = new MemoryStream())
            {
                synth.SetOutputToWaveStream(wave);
                synth.Speak(phrase);
                synth.SetOutputToNull();
                wave.Position = 0;
                engine.SetInputToWaveStream(wave);
                return WakeTray.IsWakePhrase(engine.Recognize());
            }
        }
    }

    sealed class WakeTray : ApplicationContext
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupEntry = "ChatGPTWakeWord";
        public const string Phrase = "小智小智";
        private const double SilenceSeconds = 3.0;
        private const float SpeechPeak = 0.018f;
        private readonly NotifyIcon tray;
        private readonly ToolStripMenuItem status;
        private readonly ToolStripMenuItem startup;
        private readonly Control dispatcher = new Control();
        private readonly Timer timer = new Timer();
        private readonly ChatUi ui = new ChatUi();
        private SpeechRecognitionEngine recognizer;
        private MicrophoneMeter meter;
        private bool paused;
        private bool finishing;
        private bool recordingVisible;
        private IntPtr target;
        private string threadName;
        private string lastText;
        private DateTime started;
        private DateTime lastVoice;
        private DateTime lastRecordingView;
        private DateTime textChanged;
        private DateTime nextUi;
        private DateTime nextListen;
        private int loudSamples;
        private int wakeAudioPeak;
        private DateTime nextAudioReport;
        private string lastStatus;
        private static readonly string StatusPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTWakeWord", "status.log");

        public WakeTray()
        {
            var handle = dispatcher.Handle;
            var menu = new ContextMenuStrip();
            status = new ToolStripMenuItem { Enabled = false };
            var toggle = new ToolStripMenuItem("暂停唤醒");
            toggle.Click += (s, e) =>
            {
                paused = !paused;
                toggle.Text = paused ? "继续唤醒" : "暂停唤醒";
                if (paused)
                {
                    StopListening();
                    TryCancel();
                    Reset();
                    SetStatus("已暂停");
                }
                else nextUi = DateTime.MinValue;
            };
            startup = new ToolStripMenuItem("登录 Windows 时启动");
            startup.Click += (s, e) => SetStartup(!startup.Checked);
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                startup.Checked = key != null && key.GetValue(StartupEntry) != null;
            menu.Items.Add(status);
            menu.Items.Add(toggle);
            menu.Items.Add(startup);
            menu.Items.Add("打开 Windows 声音设置", null, (s, e) =>
                Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }));
            menu.Items.Add("查看运行状态", null, (s, e) =>
            {
                if (File.Exists(StatusPath)) Process.Start("notepad.exe", "\"" + StatusPath + "\"");
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => ExitThread());
            tray = new NotifyIcon { Icon = SystemIcons.Application, Visible = true, ContextMenuStrip = menu };
            Log("助手启动");
            SetStatus("正在启动");
            timer.Interval = 100;
            timer.Tick += Tick;
            timer.Start();
        }

        public void SetStartup(bool enabled)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) key.SetValue(StartupEntry, "\"" + Application.ExecutablePath + "\"");
                else key.DeleteValue(StartupEntry, false);
            }
            startup.Checked = enabled;
        }

        public static SpeechRecognitionEngine CreateRecognizer()
        {
            var info = SpeechRecognitionEngine.InstalledRecognizers()
                .FirstOrDefault(item => item.Culture.Name == "zh-CN");
            if (info == null) throw new InvalidOperationException("缺少 Windows 普通话语音识别组件");
            var engine = new SpeechRecognitionEngine(info);
            try
            {
                var phrase = new GrammarBuilder { Culture = CultureInfo.GetCultureInfo("zh-CN") };
                phrase.Append("小智");
                phrase.Append("小智");
                engine.LoadGrammar(new Grammar(phrase));
                return engine;
            }
            catch
            {
                engine.Dispose();
                throw;
            }
        }

        private void Tick(object sender, EventArgs args)
        {
            if (paused) return;
            var now = DateTime.UtcNow;
            try
            {
                if (target != IntPtr.Zero)
                {
                    if (!finishing)
                    {
                        if (meter.Peak() >= SpeechPeak)
                        {
                            loudSamples = Math.Min(4, loudSamples + 1);
                            if (loudSamples == 4) lastVoice = now;
                        }
                        else loudSamples = Math.Max(0, loudSamples - 1);
                    }
                    if (now >= nextUi)
                    {
                        nextUi = now.AddMilliseconds(500);
                        TrackDictation(now);
                    }
                    return;
                }

                if (now < nextUi) return;
                nextUi = now.AddMilliseconds(1400);
                if (!ChatUi.Windows().Any(window => ui.Read(window).CanStart))
                {
                    StopListening();
                    SetStatus("等待 ChatGPT 打开空白输入框");
                }
                else if (recognizer == null && now >= nextListen)
                {
                    StartListening();
                    SetStatus("正在等待「小智小智」");
                }
            }
            catch (SystemException ex)
            {
                if (!Recoverable(ex)) throw;
                TryCancel();
                Reset();
                StopListening();
                nextListen = now.AddSeconds(8);
                SetStatus("稍后重试 · " + ex.Message);
            }
        }

        private void StartListening()
        {
            var input = MicrophoneMeter.DefaultInputName();
            if (IsStereoMix(input))
                throw new InvalidOperationException("默认输入是立体声混音，请选择实体麦克风");
            Log("默认录音设备：" + input);
            recognizer = CreateRecognizer();
            recognizer.SpeechRecognized += Recognized;
            recognizer.SpeechRecognitionRejected += RecognitionRejected;
            recognizer.AudioLevelUpdated += WakeAudioLevel;
            recognizer.AudioSignalProblemOccurred += (sender, args) => Post(() =>
            {
                if (sender == recognizer) Log("麦克风信号异常 " + args.AudioSignalProblem);
            });
            recognizer.SetInputToDefaultAudioDevice();
            wakeAudioPeak = 0;
            nextAudioReport = DateTime.UtcNow.AddSeconds(8);
            recognizer.RecognizeAsync(RecognizeMode.Multiple);
        }

        private void Recognized(object sender, SpeechRecognizedEventArgs args)
        {
            Post(() =>
            {
                if (paused || sender != recognizer || target != IntPtr.Zero) return;
                bool accepted = IsWakePhrase(args.Result);
                Log(string.Format("识别候选：{0}，可信度 {1:F2}", accepted ? "已唤醒" : "未唤醒", args.Result.Confidence));
                if (accepted) StartDictation();
            });
        }

        private void RecognitionRejected(object sender, SpeechRecognitionRejectedEventArgs args)
        {
            Post(() => { if (sender == recognizer) Log("检测到声音，未确认唤醒词"); });
        }

        private void WakeAudioLevel(object sender, AudioLevelUpdatedEventArgs args)
        {
            Post(() =>
            {
                if (sender != recognizer) return;
                wakeAudioPeak = Math.Max(wakeAudioPeak, args.AudioLevel);
                var now = DateTime.UtcNow;
                if (now < nextAudioReport) return;
                Log("过去 8 秒麦克风峰值 " + wakeAudioPeak + "/100");
                wakeAudioPeak = 0;
                nextAudioReport = now.AddSeconds(8);
            });
        }

        private void Post(Action action)
        {
            try { dispatcher.BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        public static bool IsWakePhrase(RecognitionResult result)
        {
            return result != null && result.Confidence >= 0.50f && result.Text.Replace(" ", "") == Phrase;
        }

        public static bool IsStereoMix(string input)
        {
            return input.IndexOf("Stereo Mix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                input.Contains("立体声混音") || input.Contains("立體聲混音");
        }

        private void StartDictation()
        {
            foreach (var window in ChatUi.Windows())
            {
                try
                {
                    var view = ui.Read(window);
                    if (!view.CanStart) continue;
                    StopListening();
                    meter = new MicrophoneMeter();
                    var current = ui.Read(window);
                    if (!current.CanStart || current.ThreadName != view.ThreadName)
                    {
                        Reset();
                        return;
                    }
                    target = window;
                    threadName = current.ThreadName;
                    started = DateTime.UtcNow;
                    nextUi = started.AddMilliseconds(350);
                    ChatUi.Invoke(current.Dictate);
                    SetStatus("正在听写 · 停顿 3 秒后发送");
                    return;
                }
                catch (SystemException ex)
                {
                    if (!Recoverable(ex)) throw;
                    TryCancel();
                    Reset();
                    nextListen = DateTime.UtcNow.AddSeconds(4);
                    SetStatus("无法开启听写 · " + ex.Message);
                    return;
                }
            }
        }

        private void TrackDictation(DateTime now)
        {
            var view = ui.Read(target);
            if (view.ThreadName != null && view.ThreadName != threadName)
            {
                Reset();
                return;
            }
            if (!finishing)
            {
                if (view.Stop == null || view.Cancel == null)
                {
                    if (view.Dictate != null && recordingVisible ||
                        (now - (recordingVisible ? lastRecordingView : started)).TotalSeconds > 5)
                    {
                        Log("ChatGPT 录音控件已关闭或未出现");
                        Reset();
                    }
                    return;
                }
                if (!recordingVisible) Log("已确认 ChatGPT 正在录音");
                recordingVisible = true;
                lastRecordingView = now;
                if (lastVoice == default(DateTime))
                {
                    if ((now - started).TotalSeconds >= 12)
                    {
                        ChatUi.Invoke(view.Cancel);
                        Log("12 秒内未检测到持续说话声，取消听写");
                        Reset();
                    }
                    return;
                }
                if ((now - lastVoice).TotalSeconds < SilenceSeconds && (now - started).TotalSeconds < 120)
                    return;
                ChatUi.Invoke(view.Stop);
                finishing = true;
                started = now;
                SetStatus("正在等待转写结果");
                return;
            }
            if ((now - started).TotalSeconds >= 30)
            {
                Reset();
                SetStatus("等待转写超时");
                return;
            }
            if (view.Stop != null || view.Cancel != null || view.Send == null || string.IsNullOrWhiteSpace(view.Text))
            {
                lastText = null;
                return;
            }
            if (lastText != view.Text)
            {
                lastText = view.Text;
                textChanged = now;
                return;
            }
            if ((now - textChanged).TotalMilliseconds < 650) return;
            ChatUi.Invoke(view.Send);
            Reset();
            nextListen = now.AddSeconds(2);
            SetStatus("已发送");
        }

        private void TryCancel()
        {
            if (target == IntPtr.Zero || finishing) return;
            try
            {
                var view = ui.Read(target);
                if (view.ThreadName == threadName && view.Cancel != null) ChatUi.Invoke(view.Cancel);
            }
            catch (SystemException ex) { if (!Recoverable(ex)) throw; }
        }

        private static bool Recoverable(SystemException error)
        {
            return error is COMException || error is InvalidOperationException || error is Win32Exception;
        }

        private void Reset()
        {
            if (meter != null) meter.Dispose();
            meter = null;
            target = IntPtr.Zero;
            finishing = false;
            recordingVisible = false;
            lastVoice = default(DateTime);
            loudSamples = 0;
            lastText = null;
        }

        private void StopListening()
        {
            var engine = recognizer;
            recognizer = null;
            if (engine == null) return;
            engine.SpeechRecognized -= Recognized;
            try { engine.RecognizeAsyncCancel(); }
            catch (InvalidOperationException) { }
            engine.Dispose();
        }

        private void SetStatus(string message)
        {
            status.Text = message;
            tray.Text = "ChatGPT 唤醒 · " + message.Substring(0, Math.Min(message.Length, 46));
            if (message != lastStatus)
            {
                Log(message);
                lastStatus = message;
            }
        }

        private static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatusPath));
                var file = new FileInfo(StatusPath);
                if (file.Exists && file.Length > 256 * 1024) File.WriteAllText(StatusPath, "");
                File.AppendAllText(StatusPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            StopListening();
            TryCancel();
            Reset();
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            timer.Dispose();
            dispatcher.Dispose();
            base.ExitThreadCore();
        }
    }
}
