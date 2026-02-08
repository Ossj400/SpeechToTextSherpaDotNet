using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NAudio.Wave;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;
using System.Media;
using SpeechToTextAI;

namespace SpeechToTxtAI
{
    public sealed partial class MainWindow : Window
    {
        private VoiceRecognitionService _voiceRecognitionService;
        private WaveInEvent? _waveIn;
        private CancellationTokenSource? _recordingCts;
        private bool _isRecording;
        private string _fullTranscript = "";
        private string _lastDisplayedText = "";
        
        private const int SampleRate = 16000;
        private const int BitsPerSample = 16;
        private const int Channels = 1;

        #region Always On Top P/Invoke
        
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        
        #endregion

        public MainWindow()
        {
            InitializeComponent();
            
            var appWindow = GetAppWindow();
            if (appWindow != null)
            {
                appWindow.Resize(new Windows.Graphics.SizeInt32(320, 350));
            }
            
            this.Activated += MainWindow_Activated;
            
            var baseDir = AppContext.BaseDirectory;
            var modelDir = Path.Combine(baseDir, "sherpa-onnx-streaming-zipformer-en-2023-06-26");
            _voiceRecognitionService = new VoiceRecognitionService(modelDir);
            InitializeServiceAsync();
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            SetAlwaysOnTop();
            this.Activated -= MainWindow_Activated;
        }

        private void SetAlwaysOnTop()
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
        }

        private Microsoft.UI.Windowing.AppWindow? GetAppWindow()
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            return Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
        }

        private async void InitializeServiceAsync()
        {
            try
            {
                TxtStatus.Text = "Loading model...";
                await _voiceRecognitionService.InitializeAsync();
                TxtStatus.Text = "Ready";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Error";
                TxtResult.Text = $"Init error: {ex.Message}";
            }
        }

        private void BtnRecord_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_fullTranscript))
            {
                CopyToClipboard(_fullTranscript);
                TxtStatus.Text = "Copied!";
            }
        }

        private void StartRecording()
        {
            _isRecording = true;
            _fullTranscript = "";
            _lastDisplayedText = "";
            TxtResult.Text = "";
            BtnCopy.Visibility = Visibility.Collapsed;
            
            IconMic.Visibility = Visibility.Collapsed;
            IconStop.Visibility = Visibility.Visible;
            TxtStatus.Text = "Recording...";
            
            _recordingCts = new CancellationTokenSource();

            _waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(SampleRate, BitsPerSample, Channels),
                BufferMilliseconds = 100
            };

            _waveIn.DataAvailable += OnAudioDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;

            _waveIn.StartRecording();
        }

        private void OnAudioDataAvailable(object? sender, WaveInEventArgs args)
        {
            if (!_isRecording || args.BytesRecorded == 0)
                return;

            try
            {
                // Convert bytes to float samples
                var samples = new float[args.BytesRecorded / 2];
                for (int i = 0; i < samples.Length; i++)
                {
                    short sample16 = BitConverter.ToInt16(args.Buffer, i * 2);
                    samples[i] = sample16 / 32768f;
                }

                // Feed audio to recognizer
                _voiceRecognitionService.AcceptAudioChunk(samples);

                // Decode available audio
                var currentText = _voiceRecognitionService.DecodeAndGetResult()?.ToLower() ?? string.Empty;
                if (currentText.Contains("copy that"))
                {
                    DispatcherQueue.TryEnqueue(StopRecording);
                }

                // Check for endpoint (pause in speech)
                if (_voiceRecognitionService.IsEndpoint())
                {
                    if (!string.IsNullOrWhiteSpace(currentText) && currentText.Length >= 2)
                    {
                        // We have a complete utterance - add to transcript
                        var finalText = currentText.Trim();
                        if (finalText != _lastDisplayedText)
                        {
                            _fullTranscript += finalText + " ";
                            _lastDisplayedText = "";
                            
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                TxtResult.Text = _fullTranscript.Trim();
                            });
                        }
                    }
                    
                    // Reset for next utterance
                    _voiceRecognitionService.Reset();
                }
                else
                {
                    // Show intermediate results (what's being said right now)
                    if (!string.IsNullOrWhiteSpace(currentText) && currentText != _lastDisplayedText)
                    {
                        _lastDisplayedText = currentText;
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            TxtResult.Text = (_fullTranscript + currentText).Trim();
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Audio processing error: {ex.Message}");
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs args)
        {
            // Get any remaining text
            var finalText = _voiceRecognitionService.GetFinalResultAndReset();
            if (!string.IsNullOrWhiteSpace(finalText) && finalText.Length >= 2 && finalText != _lastDisplayedText)
            {
                _fullTranscript += finalText.Trim() + " ";
            }

            CleanupRecording();
            
            DispatcherQueue.TryEnqueue(() =>
            {
                _fullTranscript = _fullTranscript.Trim();
                TxtResult.Text = _fullTranscript;
                
                if (!string.IsNullOrWhiteSpace(_fullTranscript))
                {
                    CopyToClipboard(_fullTranscript);
                    TxtStatus.Text = "Copied to clipboard!";
                    BtnCopy.Visibility = Visibility.Visible;
                }
                else
                {
                    TxtStatus.Text = "No speech detected";
                }
            });
        }

        private void StopRecording()
        {
            _isRecording = false;
            
            IconMic.Visibility = Visibility.Visible;
            IconStop.Visibility = Visibility.Collapsed;
            TxtStatus.Text = "Processing...";
            
            _voiceRecognitionService.InputFinished();
            _recordingCts?.Cancel();
            _waveIn?.StopRecording();
        }

        private void CopyToClipboard(string text)
        {
            try
            {
                var dataPackage = new DataPackage();
                if(text.EndsWith("copy that", StringComparison.OrdinalIgnoreCase))
                {
                    text = text.Substring(0, text.LastIndexOf("copy that", StringComparison.OrdinalIgnoreCase)).Trim();
                }
                dataPackage.SetText(text.ToLower());
                Clipboard.SetContent(dataPackage);
                SystemSounds.Asterisk.Play();
            }
            catch (Exception ex) 
            {
                throw new Exception("Couldn't copy to clipboard", ex);
            }
        }

        private void CleanupRecording()
        {
            if (_waveIn != null)
            {
                _waveIn.DataAvailable -= OnAudioDataAvailable;
                _waveIn.RecordingStopped -= OnRecordingStopped;
                _waveIn.Dispose();
                _waveIn = null;
            }
            _recordingCts?.Dispose();
            _recordingCts = null;
        }
    }
}
