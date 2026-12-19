using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;

namespace Sonatry.Unity
{
    public sealed class SonatrySpeech : MonoBehaviour
    {
        private const int MaxSeconds = 20;
        private const int NominalRate = 48000;
        private SonatryWorker worker;
        private Task<string> pending;
        private AudioClip recording;
        private string modelPath;
        private string captureDevice;
        private string utteranceId;
        private float[] meter;
        private int recordedFrames;
        private double startedAt;
        private double deadline;
        private double nextPoll;
        private bool modelReady;

        public event Action<SpeechTranscript> FinalTranscript;
        public event Action<SpeechError> Error;
        public event Action<bool> CaptureChanged;

        public string[] Devices => Microphone.devices;
        public string Device { get; set; }
        public string ModelPath
        {
            get => string.IsNullOrWhiteSpace(modelPath) ? Path.Combine(RuntimeDirectory, "model") : modelPath;
            set => modelPath = value;
        }

        public SpeechState State { get; private set; } = SpeechState.Unavailable;
        public string Status { get; private set; } = "Микрофон выключен";
        public float AudioLevel { get; private set; }
        public bool IsRecording => recording != null;
        public bool IsBusy => State == SpeechState.Preparing || State == SpeechState.RequestingPermission ||
                              State == SpeechState.Listening || State == SpeechState.Recognizing;
        public bool Ready => modelReady && !IsBusy;

        private static string RuntimeDirectory => Path.Combine(Application.streamingAssetsPath, "Sonatry");
        private static string Executable => Path.Combine(RuntimeDirectory, SonatryWorker.Name);
        private static double Now => Time.realtimeSinceStartupAsDouble;

        public SpeechCapabilities GetCapabilities()
        {
            return new SpeechCapabilities(File.Exists(Executable) && Directory.Exists(ModelPath), ModelPath, Devices);
        }

        private void Start() => Prepare();

        private void OnEnable()
        {
            // AddComponent callers can set ModelPath before the first Start.
            if (didStart)
                Prepare();
        }

        public void Prepare()
        {
            if (!isActiveAndEnabled || IsBusy)
                return;
            if (modelReady)
            {
                SetState(SpeechState.Ready, "Готов к записи.");
                return;
            }
            if (!File.Exists(Executable))
            {
                Fail("worker_missing", "В сборке нет локального адаптера Sonatry.");
                return;
            }
            if (!Directory.Exists(ModelPath))
            {
                Fail("model_missing", "Не найдена локальная модель Sonatry.");
                return;
            }
            try
            {
                worker = new SonatryWorker(Executable, Path.GetFullPath(ModelPath));
                pending = worker.ReadReady();
                deadline = Now + 30;
                SetState(SpeechState.Preparing, "Sonatry загружает модель…");
            }
            catch (Exception exception) when (exception is IOException || exception is Win32Exception)
            {
                StopWorker();
                Fail("worker_start", "Не удалось запустить Sonatry. " + exception.Message);
            }
        }

        public void StartUtterance()
        {
            if (!Ready || !CheckPermission())
                return;
            captureDevice = string.IsNullOrEmpty(Device) ? null : Device;
            var devices = Devices;
            if (devices.Length == 0 || (captureDevice != null && Array.IndexOf(devices, captureDevice) < 0))
            {
                Fail("microphone_unavailable", "Выбранный микрофон недоступен.");
                return;
            }
            utteranceId = Guid.NewGuid().ToString("N");
            recordedFrames = 0;
            try
            {
                Microphone.GetDeviceCaps(captureDevice, out int minimum, out int maximum);
                int rate = maximum > 0 ? Mathf.Clamp(NominalRate, Math.Max(1, minimum), maximum) : NominalRate;
                recording = Microphone.Start(captureDevice, false, MaxSeconds + 1, rate);
            }
            catch (ArgumentException) { }
            if (recording == null)
            {
                Fail("capture_failed", "Не удалось начать запись. Проверьте микрофон и системное разрешение.");
                return;
            }
            meter = new float[512 * recording.channels];
            startedAt = Now;
            nextPoll = startedAt;
            SetState(SpeechState.Listening, "Слушаю…");
            CaptureChanged?.Invoke(true);
        }

        public void StopUtterance()
        {
            if (!IsRecording)
                return;
            startedAt = Now;
            int frames = Math.Min(recording.frequency * MaxSeconds,
                Math.Max(recordedFrames, Microphone.GetPosition(captureDevice)));
            int rate = recording.frequency;
            int channels = recording.channels;
            var samples = new float[frames * channels];
            Microphone.End(captureDevice);
            bool read = frames > 0 && recording.GetData(samples, 0);
            ReleaseClip();
            if (!read)
            {
                Fail("empty_audio", "Нет записанного звука.");
                return;
            }
            pending = worker.Transcribe(samples, rate, channels);
            deadline = startedAt + 20;
            SetState(SpeechState.Recognizing, "Распознаю…");
        }

        public void CancelUtterance()
        {
            if (IsRecording)
            {
                Microphone.End(captureDevice);
                ReleaseClip();
                SetState(SpeechState.Ready, "Запись отменена.");
            }
            else if (State == SpeechState.Recognizing || State == SpeechState.Preparing)
            {
                StopWorker();
                SetState(SpeechState.Unavailable, "Распознавание отменено.");
                Prepare();
            }
        }

        private void Update()
        {
            if (pending != null)
                PollWorker();
            else if (modelReady && !worker.Alive)
            {
                CancelUtterance();
                StopWorker();
                Fail("worker_exited", "Sonatry завершил работу. Подключите распознавание заново.");
            }
            if (State == SpeechState.RequestingPermission && Now >= nextPoll)
                CheckPermission();
            if (IsRecording)
                UpdateMeter();
        }

        private void PollWorker()
        {
            if (!pending.IsCompleted)
            {
                if (Now >= deadline)
                {
                    StopWorker();
                    Fail("speech_timeout", "Sonatry не ответил вовремя.");
                }
                return;
            }
            var completed = pending;
            pending = null;
            if (completed.IsFaulted || completed.IsCanceled)
            {
                _ = completed.Exception;
                StopWorker();
                Fail("worker_exited", "Связь с Sonatry прервалась. Подключите распознавание заново.");
                return;
            }
            WorkerMessage reply;
            try
            {
                reply = JsonUtility.FromJson<WorkerMessage>(completed.Result);
            }
            catch (ArgumentException)
            {
                reply = null;
            }
            if (reply?.kind == "ready" && State == SpeechState.Preparing)
            {
                modelReady = true;
                SetState(SpeechState.Ready, "Готов к записи.");
            }
            else if (reply?.kind == "final" && State == SpeechState.Recognizing)
            {
                if (string.IsNullOrWhiteSpace(reply.text))
                {
                    Fail("speech_empty", "Sonatry не разобрал фразу. Попробуй ещё раз.");
                    return;
                }
                SetState(SpeechState.TranscriptReady, "Текст готов");
                FinalTranscript?.Invoke(new SpeechTranscript(utteranceId, reply.text, reply.language,
                    (Now - startedAt) * 1000));
            }
            else
            {
                if (!modelReady || reply?.kind != "error")
                    StopWorker();
                Fail(reply?.code ?? "invalid_worker_reply", DescribeError(reply));
            }
        }

        private static string DescribeError(WorkerMessage reply)
        {
            switch (reply?.code)
            {
                case "quiet_audio": return "Микрофон почти не слышен. Повтори фразу чуть громче.";
                case "model_missing": return "Не найдена локальная модель Sonatry.";
                case "model_load_failed": return "Sonatry не смог открыть модель. Проверьте файл.";
                default: return "Ошибка Sonatry. " + reply?.message;
            }
        }

        private void UpdateMeter()
        {
            int position = Microphone.GetPosition(captureDevice);
            recordedFrames = Math.Max(position, recordedFrames);
            if (position >= recording.frequency * MaxSeconds || Now - startedAt > MaxSeconds + 0.5)
            {
                StopUtterance();
                return;
            }
            if (position <= 0 && Now - startedAt > 2)
            {
                CancelUtterance();
                Fail("capture_stalled", "Микрофон не передаёт звук. Проверьте устройство и разрешение.");
                return;
            }
            if (position < 512 || Now < nextPoll)
                return;
            nextPoll = Now + 0.05;
            if (recording.GetData(meter, position - 512))
            {
                float squareSum = 0;
                foreach (float sample in meter)
                    squareSum += sample * sample;
                AudioLevel = Mathf.Sqrt(squareSum / meter.Length);
            }
        }

        private bool CheckPermission()
        {
#if UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
            int status;
            try
            {
                status = SonatryMicrophoneAuthorization();
                if (status == 0)
                {
                    if (State != SpeechState.RequestingPermission)
                    {
                        SonatryRequestMicrophoneAccess();
                        SetState(SpeechState.RequestingPermission, "Разрешите доступ к микрофону в macOS.");
                    }
                    nextPoll = Now + 0.2;
                    return false;
                }
            }
            catch (Exception exception) when (exception is DllNotFoundException || exception is EntryPointNotFoundException)
            {
                Fail("permission_plugin_missing", "В сборке нет модуля разрешения микрофона macOS.");
                return false;
            }
            if (status != 3)
            {
                Fail("permission_denied", "Нет доступа к микрофону. Разрешите его в настройках конфиденциальности macOS.");
                return false;
            }
            if (State == SpeechState.RequestingPermission)
                SetState(SpeechState.Ready, "Доступ к микрофону разрешён.");
#endif
            return true;
        }

#if UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
        [DllImport("SonatryMicrophone")]
        private static extern int SonatryMicrophoneAuthorization();

        [DllImport("SonatryMicrophone")]
        private static extern void SonatryRequestMicrophoneAccess();
#endif

        private void ReleaseClip()
        {
            Destroy(recording);
            recording = null;
            meter = null;
            AudioLevel = 0;
            CaptureChanged?.Invoke(false);
        }

        private void StopWorker()
        {
            if (pending != null)
                _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            pending = null;
            modelReady = false;
            worker?.Dispose();
            worker = null;
        }

        private void SetState(SpeechState state, string status)
        {
            State = state;
            Status = status;
        }

        private void Fail(string code, string message)
        {
            SetState(SpeechState.Error, message);
            Error?.Invoke(new SpeechError(code, message));
        }

        private void OnApplicationFocus(bool focus)
        {
            if (!focus && IsRecording)
                CancelUtterance();
        }

        private void OnDisable()
        {
            if (IsRecording)
                CancelUtterance();
            StopWorker();
            SetState(SpeechState.Unavailable, "Микрофон выключен");
        }
    }
}
