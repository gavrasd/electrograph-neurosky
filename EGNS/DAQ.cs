using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;
using OpenCvSharp;
using OpenCvSharp.Extensions;

namespace EGNS
{
    public partial class DAQ : Form
    {
        private const int BaudRate = 57600;
        private const byte SyncByte = 0xAA;
        private const byte ExtendedCode = 0x55;
        private const byte SignalCode = 0x02;
        private const byte AttentionCode = 0x04;
        private const byte MeditationCode = 0x05;
        private const byte ArtifactStrengthCode = 0x16;
        private const byte RawWaveCode = 0x80;
        private const int SamplingRate = 512;
        private const int ESenseMaximum = 100;
        private const int MaxArtifactStrength = 255;
        private const int MinNativeArtifact = 50;
        private const int UiIntervalMs = 100;
        private const int ChartIntervalMs = 50;
        private const int ReportIntervalMs = 1000;
        private const int ArtifactHoldMs = 1000;
        private const int SegmentDurationSeconds = 60;
        private const int ChartBatchSize = 16;
        private const int ChartSegmentSampleCount = SamplingRate * SegmentDurationSeconds;
        private const int MaximumPayloadLength = 169;
        private const int PortTimeoutMs = 8000;
        private const int PortRetryMs = 2000;
        private const int SilenceTimeoutMs = 5000;
        private const int LogLimit = 250000;
        private const int FlushIntervalMs = 1000;
        private const int DefaultWebcamIndex = 0;
        private const double DefaultWebcamFrameRate = 30.0;
        private const int WebcamRetryMs = 50;
        private const string SampleLogHeader = "Sample;Block;Pos;Time;Type;Att;Med;Artifact";
        private readonly object recordingLock = new object();
        private readonly object videoLock = new object();
        private readonly object rawChartLock = new object();
        private readonly object errorLock = new object();
        private readonly HashSet<string> reportedErrors = new HashSet<string>();
        private readonly Queue<RawChartPoint> rawChartQueue = new Queue<RawChartPoint>(128);
        private readonly List<RawChartPoint> rawBuffer = new List<RawChartPoint>(128);
        private readonly Queue<RmsChartPoint> rmsQueue = new Queue<RmsChartPoint>(64);
        private readonly List<RmsChartPoint> rmsDrainBuffer = new List<RmsChartPoint>(64);
        private readonly Queue<ArtifactMarker> artifactQueue = new Queue<ArtifactMarker>(16);
        private readonly List<ArtifactMarker> artifactBuffer = new List<ArtifactMarker>(16);
        private readonly List<StripLine> artifactMarkers = new List<StripLine>();
        private bool artifactMarkersEnabled;
        private readonly Guna.UI2.WinForms.Guna2ToggleSwitch tglArtifact;
        private readonly StringBuilder sampleLogBuilder = new StringBuilder(SamplingRate * 20);
        private readonly System.Windows.Forms.Timer uiTimer;
        private readonly ArtifactDetector detector = new ArtifactDetector(SamplingRate);
        private int detectorGeneration = -1;
        private bool signalSeen;
        private int signalLevel;
        private CancellationTokenSource connectionCancellation;
        private Task connectionTask;
        private SerialPort activePort;
        private CancellationTokenSource webcamCancellation;
        private Task webcamTask;
        private VideoCapture webcamCapture;
        private Recorder recordingWriter;
        private long recordedSampleCount;
        private VideoWriter videoWriter;
        private string videoRecordingFilePath;
        private long recordedVideoFrameCount;
        private long videoRecordingStartTimestamp;
        private double webcamFrameRate = DefaultWebcamFrameRate;
        private double videoWriterFrameRate = DefaultWebcamFrameRate;
        private OpenCvSharp.Size webcamFrameSize;
        private int webcamReady;
        private int previewPending;
        private int recordingGeneration;
        private int activeRecordingGeneration;
        private int stopRequested;
        private int logStop;
        private long totalSampleCount;
        private long totalBlockCount;
        private int chartIndex;
        private int rawChartGeneration;
        private int rmsSecondIndex;
        private int rmsGeneration;
        private bool rmsClearRequested;
        private int latestAttention;
        private int latestMeditation;
        private int sampleArtifact;
        private int displayArtifact;
        private long artifactDisplayUntilTimestamp;
        private int connectionEstablished;
        private bool rawChartClearRequested;
        private int rawYAxisLastUpdatedSecond = -1;
        private volatile bool closing;
        private readonly int uiThread = Thread.CurrentThread.ManagedThreadId;
        private Bitmap preview;
        private long measurementStartTimestamp;
        private long lastElapsedSecond = -1;
        private string lastElapsedTimeText = "00:00:00";
        private bool backgroundReady;
        private int backgroundArgb;
        private volatile bool UnitConversion;
        private volatile int FeatureMode;
        private static readonly Color ActiveButtonFillColor = Color.FromArgb(81, 88, 164);
        private static readonly Color StatisticsDarkColor = Color.FromArgb(11, 12, 25);
        private static readonly Color StatisticsGridColor = Color.FromArgb(226, 226, 226);
        private const int StatisticsVisibleSeconds = 10;
        private string startText;
        private Color connectionColor;
        private Color startColor;

        private struct RawChartPoint
        {
            public int Generation;
            public bool ClearBeforeAdding;
            public double TimeSeconds;
            public double Value;
        }

        private struct RmsChartPoint
        {
            public int Generation;
            public bool ClearBeforeAdding;
            public double TimeSeconds;
            public double Rms;
        }

        private struct ArtifactMarker
        {
            public int Generation;
            public double TimeSeconds;
        }

        private struct BlockReport
        {
            public long Total;
            public int Buffered;

            public string Update(long total, int buffered, bool final, out string marker)
            {
                long processed = total - Total;
                long received = processed + buffered - Buffered;
                marker = final ? "[F]" : processed == 0 ? "[W]" : buffered > 0 ? "[B]" : "[✓]";
                if (final && processed == 0 && received == 0 && buffered == 0)
                {
                    return null;
                }

                string message = "Block | Received: " + received.ToString(CultureInfo.InvariantCulture) + " | Processed: " + processed.ToString(CultureInfo.InvariantCulture) + " | Buffer: " + Buffered.ToString(CultureInfo.InvariantCulture) + " -> " + buffered.ToString(CultureInfo.InvariantCulture) + " | Total: " + total.ToString(CultureInfo.InvariantCulture) + (final ? " | Final |" : " |");
                Total = total;
                Buffered = buffered;
                return message;
            }
        }

        private enum PacketReadStatus
        {
            Valid,
            Timeout,
            Invalid,
            Disconnected,
            Cancelled
        }

        public DAQ()
        {
            InitializeComponent();
            tglArtifact = ArtifactToggle.Configure(btnArtifact, prgArtifact, artifactMarkersEnabled, ArtifactToggle_CheckedChanged);
            ChartHelper.ConfigureSenseLabels(lblAttention, lblMeditation);
            SetupRawOptions();
            SetupRawChart();
            SetupRmsChart();
            SetBackground(BackColor);
            ChartHelper.ConfigureSenseBars(prgAttention, prgMeditation, prgArtifact, ESenseMaximum, MaxArtifactStrength);
            uiTimer = new System.Windows.Forms.Timer();
            uiTimer.Interval = UiIntervalMs;
            uiTimer.Tick += UiTick;
            ResetClock();
            Load -= DAQ_Load;
            Load += DAQ_Load;
            FormClosing += DAQ_FormClosing;
            btnConnection.Click -= btnConnection_Click;
            btnConnection.Click += btnConnection_Click;
            connectionColor = btnConnection.FillColor;
            startColor = btnStart.FillColor;
            startText = btnStart.Text;
            btnConnection.Enabled = true;
            btnStart.Enabled = false;
            UpdateConnectionButton(false);
            UpdateStartButton(false);
            ClearSampleLog();
        }

        private void DAQ_Load(object sender, EventArgs e)
        {
            uiTimer.Start();
            BindZoom();
            if (picVideo != null && !picVideo.IsDisposed)
            {
                picVideo.SizeMode = PictureBoxSizeMode.Zoom;
            }

            StartWebcamPreview();
        }

        private void DAQ_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (closing)
                return;
            closing = true;
            uiTimer.Stop();
            uiTimer.Tick -= UiTick;
            uiTimer.Dispose();
            CancellationTokenSource cancellation = Interlocked.CompareExchange(ref connectionCancellation, null, null);
            if (cancellation != null)
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            Load -= DAQ_Load;
            UnbindZoom();
            CloseActivePortNoThrow();
            Task worker = connectionTask;
            if (worker != null)
            {
                try
                {
                    worker.Wait();
                }
                catch (AggregateException)
                {
                }
            }

            StopRecording(false);
            StopWebcamPreview(true);
            Interlocked.Exchange(ref preview, null)?.Dispose();
            ClearPreview();
        }

        private void btnConnection_Click(object sender, EventArgs e)
        {
            if (connectionTask != null && !connectionTask.IsCompleted)
            {
                RequestDisconnect();
                return;
            }

            StartConnection();
        }

        private void StartConnection()
        {
            StopRecording(false);
            if (!IsWebcamReady())
            {
                StartWebcamPreview();
            }

            txtLog.Clear();
            ClearSampleLog();
            ResetRawChart();
            Interlocked.Exchange(ref totalSampleCount, 0);
            Interlocked.Exchange(ref totalBlockCount, 0);
            Interlocked.Exchange(ref connectionEstablished, 0);
            CancellationTokenSource cancellation = new CancellationTokenSource();
            Interlocked.Exchange(ref connectionCancellation, cancellation);
            CancellationToken token = cancellation.Token;
            btnConnection.Enabled = true;
            btnStart.Enabled = false;
            UpdateConnectionButton(true);
            UpdateStartButton(false);
            AppendConnectionLog("Searching for NeuroSky device...");
            Task worker = Task.Run(() => ConnectionLoop(token), token);
            connectionTask = worker;
            worker.ContinueWith(completedTask =>
            {
                if (completedTask.IsFaulted && completedTask.Exception != null)
                {
                    AppendConnectionLog("Device connection stopped unexpectedly.");
                }

                Interlocked.Exchange(ref connectionEstablished, 0);
                StopRecording(!closing);
                OnUi(() =>
                {
                    if (!ReferenceEquals(connectionTask, worker))
                    {
                        return;
                    }

                    connectionTask = null;
                    btnConnection.Enabled = true;
                    btnStart.Enabled = false;
                    UpdateConnectionButton(false);
                    UpdateStartButton(false);
                    if (!closing)
                    {
                        AppendConnectionLog("Device search stopped.");
                    }
                });
                Interlocked.CompareExchange(ref connectionCancellation, null, cancellation);
                cancellation.Dispose();
            }, TaskScheduler.Default);
        }

        private void ConnectionLoop(CancellationToken token)
        {
            string previousPortList = null;
            while (!token.IsCancellationRequested)
            {
                string[] ports;
                try
                {
                    ports = SerialPort.GetPortNames();
                    Array.Sort(ports, ComparePortNames);
                }
                catch (Exception)
                {
                    AppendConnectionLog("Could not check available device ports.");
                    WaitForCancellation(token, PortRetryMs);
                    continue;
                }

                string currentPortList = string.Join(", ", ports);
                if (!string.Equals(previousPortList, currentPortList, StringComparison.OrdinalIgnoreCase))
                {
                    AppendConnectionLog(ports.Length == 0 ? "No device found. Retrying..." : "Device ports found: " + ports.Length.ToString(CultureInfo.InvariantCulture));
                    previousPortList = currentPortList;
                }

                if (ports.Length == 0)
                {
                    WaitForCancellation(token, PortRetryMs);
                    continue;
                }

                bool deviceFound = false;
                foreach (string portName in ports)
                {
                    token.ThrowIfCancellationRequested();
                    AppendConnectionLog("Checking " + portName + "...");
                    bool thisPortWasConnected = false;
                    try
                    {
                        using (SerialPort port = CreatePort(portName))
                        {
                            Interlocked.Exchange(ref activePort, port);
                            AppendConnectionLog("Opening " + portName + "...");
                            port.Open();
                            if (WaitForCancellation(token, 750))
                            {
                                return;
                            }

                            TryDiscardBuffers(port);
                            AppendConnectionLog(portName + " opened. Checking device...");
                            byte[] packetBuffer = new byte[MaximumPayloadLength];
                            int firstPayloadLength;
                            bool detected = WaitForValidPacket(port, PortTimeoutMs, token, packetBuffer, out firstPayloadLength);
                            if (!detected)
                            {
                                AppendConnectionLog("No NeuroSky device found on " + portName + ".");
                                continue;
                            }

                            deviceFound = true;
                            thisPortWasConnected = true;
                            SetConnectionEstablished(true);
                            ResetRawChart();
                            AppendConnectionLog("NeuroSky device connected on " + portName + ".");
                            AppendConnectionLog("Data received.");
                            ReadLoop(port, packetBuffer, firstPayloadLength, token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        AppendConnectionLog("Could not open " + portName + ".");
                    }
                    catch (IOException)
                    {
                        AppendConnectionLog("Connection error on " + portName + ".");
                    }
                    catch (TimeoutException)
                    {
                        AppendConnectionLog(portName + " did not respond.");
                    }
                    catch (Exception)
                    {
                        AppendConnectionLog("Unexpected connection error on " + portName + ".");
                    }
                    finally
                    {
                        if (thisPortWasConnected)
                        {
                            SetConnectionEstablished(false);
                        }

                        Interlocked.Exchange(ref activePort, null);
                    }

                    if (deviceFound)
                    {
                        if (!token.IsCancellationRequested)
                        {
                            AppendConnectionLog("NeuroSky connection lost. Searching again...");
                        }

                        break;
                    }
                }

                if (token.IsCancellationRequested)
                {
                    break;
                }

                if (!deviceFound)
                {
                    AppendConnectionLog("NeuroSky device not found. Retrying...");
                }

                WaitForCancellation(token, PortRetryMs);
            }
        }

        private void SetConnectionEstablished(bool connected)
        {
            Interlocked.Exchange(ref connectionEstablished, connected ? 1 : 0);
            UpdateRecordingButton();
        }

        private bool IsConnectionEstablished()
        {
            return Interlocked.CompareExchange(ref connectionEstablished, 0, 0) == 1;
        }

        private void UpdateConnectionButton(bool connected)
        {
            OnUi(() =>
            {
                if (btnConnection == null || btnConnection.IsDisposed)
                {
                    return;
                }

                btnConnection.FillColor = connected ? ActiveButtonFillColor : connectionColor;
            });
        }

        private void RequestDisconnect()
        {
            CancellationTokenSource cancellation = Interlocked.CompareExchange(ref connectionCancellation, null, null);
            if (cancellation == null)
            {
                return;
            }

            try
            {
                if (cancellation.IsCancellationRequested)
                {
                    return;
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            AppendConnectionLog("Disconnecting NeuroSky device...");
            btnConnection.Enabled = false;
            btnStart.Enabled = false;
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            CloseActivePortNoThrow();
        }

        private void CloseActivePortNoThrow()
        {
            SerialPort port = Interlocked.CompareExchange(ref activePort, null, null);
            if (port == null)
            {
                return;
            }

            try
            {
                port.Close();
            }
            catch
            {
            }
        }

        private static SerialPort CreatePort(string portName)
        {
            SerialPort port = new SerialPort(portName, BaudRate, Parity.None, 8, StopBits.One);
            port.Handshake = Handshake.None;
            port.DtrEnable = false;
            port.RtsEnable = false;
            port.ReadTimeout = 500;
            port.WriteTimeout = 2000;
            port.ReadBufferSize = 8192;
            port.WriteBufferSize = 2048;
            return port;
        }

        private static int ComparePortNames(string left, string right)
        {
            int leftNumber = GetPortNumber(left);
            int rightNumber = GetPortNumber(right);
            int numberComparison = leftNumber.CompareTo(rightNumber);
            return numberComparison != 0 ? numberComparison : StringComparer.OrdinalIgnoreCase.Compare(left, right);
        }

        private static int GetPortNumber(string portName)
        {
            if (string.IsNullOrWhiteSpace(portName))
            {
                return int.MaxValue;
            }

            int portNumber = 0;
            bool hasDigit = false;
            for (int i = 0; i < portName.Length; i++)
            {
                char character = portName[i];
                if (character < '0' || character > '9')
                {
                    continue;
                }

                hasDigit = true;
                int digit = character - '0';
                if (portNumber > (int.MaxValue - digit) / 10)
                {
                    return int.MaxValue;
                }

                portNumber = portNumber * 10 + digit;
            }

            return hasDigit ? portNumber : int.MaxValue;
        }

        private static bool WaitForCancellation(CancellationToken token, int milliseconds)
        {
            return token.WaitHandle.WaitOne(milliseconds);
        }

        private static void TryDiscardBuffers(SerialPort port)
        {
            try
            {
                port.DiscardInBuffer();
            }
            catch
            {
            }

            try
            {
                port.DiscardOutBuffer();
            }
            catch
            {
            }
        }

        private bool WaitForValidPacket(SerialPort port, int timeoutMilliseconds, CancellationToken token, byte[] payloadBuffer, out int firstPayloadLength)
        {
            firstPayloadLength = 0;
            Stopwatch timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                token.ThrowIfCancellationRequested();
                int payloadLength;
                PacketReadStatus status = ReadPacket(port, token, payloadBuffer, out payloadLength);
                switch (status)
                {
                    case PacketReadStatus.Valid:
                        if (payloadLength > 0)
                        {
                            firstPayloadLength = payloadLength;
                            return true;
                        }

                        break;
                    case PacketReadStatus.Invalid:
                    case PacketReadStatus.Timeout:
                        break;
                    case PacketReadStatus.Cancelled:
                        throw new OperationCanceledException(token);
                    case PacketReadStatus.Disconnected:
                        return false;
                }
            }

            return false;
        }

        private void ReadLoop(SerialPort port, byte[] packetBuffer, int firstPayloadLength, CancellationToken token)
        {
            List<short> samples = new List<short>(SamplingRate + 64);
            short[] block = new short[SamplingRate];
            int charted = 0;
            int generation = Volatile.Read(ref recordingGeneration);
            Stopwatch chartTimer = Stopwatch.StartNew();
            Stopwatch flushTimer = Stopwatch.StartNew();
            Stopwatch packetTimer = Stopwatch.StartNew();
            Stopwatch reportTimer = Stopwatch.StartNew();
            BlockReport report = new BlockReport
            {
                Total = Interlocked.Read(ref totalSampleCount)
            };
            detector.Reset();
            detectorGeneration = -1;
            signalSeen = false;
            Volatile.Write(ref signalLevel, 0);
            try
            {
                if (firstPayloadLength > 0)
                {
                    ExtractValues(packetBuffer, firstPayloadLength, samples, charted);
                }

                while (!token.IsCancellationRequested && port.IsOpen)
                {
                    SyncRecording(ref generation, samples, ref charted, block);
                    PublishBlocks(samples, ref charted, block, generation, false);
                    if (reportTimer.ElapsedMilliseconds >= ReportIntervalMs)
                    {
                        ReportBlocks(samples.Count, false, ref report);
                        reportTimer.Restart();
                    }

                    int payloadLength;
                    PacketReadStatus status = ReadPacket(port, token, packetBuffer, out payloadLength);
                    if (status == PacketReadStatus.Cancelled || status == PacketReadStatus.Disconnected)
                    {
                        break;
                    }

                    SyncRecording(ref generation, samples, ref charted, block);
                    if (status == PacketReadStatus.Valid)
                    {
                        packetTimer.Restart();
                        if (payloadLength > 0)
                        {
                            ExtractValues(packetBuffer, payloadLength, samples, charted);
                        }
                    }

                    PublishBlocks(samples, ref charted, block, generation, false);
                    if (chartTimer.ElapsedMilliseconds >= ChartIntervalMs)
                    {
                        QueueRawSamples(samples, ref charted);
                        chartTimer.Restart();
                    }

                    if (flushTimer.ElapsedMilliseconds >= FlushIntervalMs)
                    {
                        FlushRecordingWriter();
                        flushTimer.Restart();
                    }

                    if (packetTimer.ElapsedMilliseconds >= SilenceTimeoutMs)
                    {
                        AppendConnectionLog("No data for " + (SilenceTimeoutMs / 1000) + " second. Reconnecting...");
                        break;
                    }
                }
            }
            finally
            {
                PublishBlocks(samples, ref charted, block, generation, true);
                ReportBlocks(samples.Count, true, ref report);
                FlushRecordingWriter();
                if (generation == Volatile.Read(ref activeRecordingGeneration))
                {
                    StopRecording(!closing);
                }
            }
        }

        private PacketReadStatus ReadPacket(SerialPort port, CancellationToken token, byte[] payloadBuffer, out int payloadLength)
        {
            payloadLength = 0;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int firstByte = port.ReadByte();
                    if (firstByte != SyncByte)
                    {
                        continue;
                    }

                    int secondByte = port.ReadByte();
                    if (secondByte != SyncByte)
                    {
                        continue;
                    }

                    int length = port.ReadByte();
                    if (length <= 0 || length > MaximumPayloadLength || payloadBuffer == null || payloadBuffer.Length < length)
                    {
                        return PacketReadStatus.Invalid;
                    }

                    ReadExact(port, payloadBuffer, 0, length, token);
                    int receivedChecksum = port.ReadByte();
                    if (receivedChecksum < 0)
                    {
                        return PacketReadStatus.Invalid;
                    }

                    int sum = 0;
                    for (int i = 0; i < length; i++)
                    {
                        sum += payloadBuffer[i];
                    }

                    byte calculatedChecksum = (byte)(~(sum & 0xFF));
                    if (receivedChecksum != calculatedChecksum)
                    {
                        return PacketReadStatus.Invalid;
                    }

                    payloadLength = length;
                    return PacketReadStatus.Valid;
                }
            }
            catch (OperationCanceledException)
            {
                return PacketReadStatus.Cancelled;
            }
            catch (TimeoutException)
            {
                return PacketReadStatus.Timeout;
            }
            catch (IOException)
            {
                return PacketReadStatus.Disconnected;
            }
            catch (InvalidOperationException)
            {
                return PacketReadStatus.Disconnected;
            }
            catch (UnauthorizedAccessException)
            {
                return PacketReadStatus.Disconnected;
            }
        }

        private static void ReadExact(SerialPort port, byte[] buffer, int offset, int count, CancellationToken token)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                token.ThrowIfCancellationRequested();
                int read = port.Read(buffer, offset + totalRead, count - totalRead);
                if (read <= 0)
                {
                    throw new IOException("The serial port returned fewer bytes than required to complete the packet.");
                }

                totalRead += read;
            }
        }

        private void ExtractValues(byte[] payload, int payloadLength, List<short> destination, int charted)
        {
            if (payload == null)
            {
                throw new ArgumentNullException(nameof(payload));
            }

            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }

            int index = 0;
            while (index < payloadLength)
            {
                int extendedCodeLevel = 0;
                while (index < payloadLength && payload[index] == ExtendedCode)
                {
                    extendedCodeLevel++;
                    index++;
                }

                if (index >= payloadLength)
                {
                    break;
                }

                byte code = payload[index++];
                int valueLength;
                if (code < 0x80)
                {
                    valueLength = 1;
                }
                else
                {
                    if (index >= payloadLength)
                    {
                        break;
                    }

                    valueLength = payload[index++];
                }

                if (index + valueLength > payloadLength)
                {
                    break;
                }

                if (extendedCodeLevel == 0)
                {
                    if (code == RawWaveCode && valueLength == 2)
                    {
                        short rawValue = (short)((payload[index] << 8) | payload[index + 1]);
                        int markerGeneration;
                        double markerTime;
                        int pendingOffset = Math.Max(0, destination.Count - charted);
                        GetChartPosition(pendingOffset, out markerGeneration, out markerTime);
                        destination.Add(rawValue);
                        ProcessSample(rawValue, markerGeneration, markerTime);
                    }
                    else if (valueLength == 1)
                    {
                        UpdateSenseValue(code, payload[index]);
                    }
                }

                index += valueLength;
            }
        }

        private void UpdateSenseValue(byte code, int value)
        {
            switch (code)
            {
                case SignalCode:
                    Volatile.Write(ref signalLevel, Math.Max(0, Math.Min(255, value)));
                    signalSeen = true;
                    break;
                case AttentionCode:
                    Volatile.Write(ref latestAttention, Math.Max(0, Math.Min(ESenseMaximum, value)));
                    break;
                case MeditationCode:
                    Volatile.Write(ref latestMeditation, Math.Max(0, Math.Min(ESenseMaximum, value)));
                    break;
                case ArtifactStrengthCode:
                    if (value >= MinNativeArtifact)
                        SaveDeviceEvent(value);
                    break;
            }
        }

        private static void UpdateMaximum(ref int target, int value)
        {
            int observed = Volatile.Read(ref target);
            while (value > observed)
            {
                int previous = Interlocked.CompareExchange(ref target, value, observed);
                if (previous == observed)
                {
                    return;
                }

                observed = previous;
            }
        }

        private void ResetSense()
        {
            Interlocked.Exchange(ref latestAttention, 0);
            Interlocked.Exchange(ref latestMeditation, 0);
            Interlocked.Exchange(ref sampleArtifact, 0);
            Interlocked.Exchange(ref displayArtifact, 0);
            Interlocked.Exchange(ref artifactDisplayUntilTimestamp, 0);
        }

        private void btnStart_Click(object sender, EventArgs e)
        {
            if (IsRecording())
            {
                RequestRecordingStop(true);
                return;
            }

            string samplePath = SelectRecordingFilePath();
            if (string.IsNullOrWhiteSpace(samplePath))
            {
                AppendConnectionLog("Recording cancelled: no EGNS file selected.");
                return;
            }

            bool? recordWebcam = AskRecordWebcam();
            if (!recordWebcam.HasValue)
            {
                return;
            }

            StartRecording(samplePath, recordWebcam.Value);
        }

        private string SelectRecordingFilePath()
        {
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Select EGNS Output File";
                dialog.Filter = "EGNS files (*.egns)|*.egns";
                dialog.FilterIndex = 1;
                dialog.DefaultExt = "egns";
                dialog.AddExtension = true;
                dialog.CheckPathExists = true;
                dialog.OverwritePrompt = true;
                dialog.RestoreDirectory = true;
                dialog.SupportMultiDottedExtensions = false;
                dialog.ValidateNames = true;
                dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                dialog.FileName = "egns_" + timestamp + ".egns";
                while (true)
                {
                    DialogResult result = dialog.ShowDialog(this);
                    if (result != DialogResult.OK)
                    {
                        return null;
                    }

                    string selectedPath = dialog.FileName;
                    string extension = Path.GetExtension(selectedPath);
                    if (string.Equals(extension, ".egns", StringComparison.OrdinalIgnoreCase))
                    {
                        return selectedPath;
                    }

                    MessageBox.Show(this, "The selected output file must use the .egns extension.", "Unsupported File Type", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private string SelectVideoRecordingFilePath(string samplePath)
        {
            string initialDirectory = Path.GetDirectoryName(samplePath);
            if (string.IsNullOrWhiteSpace(initialDirectory) || !Directory.Exists(initialDirectory))
            {
                initialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }

            string sampleBaseName = Path.GetFileNameWithoutExtension(samplePath);
            if (string.IsNullOrWhiteSpace(sampleBaseName))
                sampleBaseName = "egns_recording";
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Select Video Output File";
                dialog.Filter = "AVI video files (*.avi)|*.avi";
                dialog.FilterIndex = 1;
                dialog.DefaultExt = "avi";
                dialog.AddExtension = true;
                dialog.CheckPathExists = true;
                dialog.OverwritePrompt = true;
                dialog.RestoreDirectory = true;
                dialog.SupportMultiDottedExtensions = false;
                dialog.ValidateNames = true;
                dialog.InitialDirectory = initialDirectory;
                dialog.FileName = sampleBaseName + "_webcam.avi";
                while (true)
                {
                    DialogResult result = dialog.ShowDialog(this);
                    if (result != DialogResult.OK)
                    {
                        return null;
                    }

                    string selectedPath = dialog.FileName;
                    string extension = Path.GetExtension(selectedPath);
                    if (string.Equals(extension, ".avi", StringComparison.OrdinalIgnoreCase))
                    {
                        return selectedPath;
                    }

                    MessageBox.Show(this, "The selected video file must use the .avi extension.", "Unsupported File Type", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private bool? AskRecordWebcam()
        {
            if (IsWebcamReady())
            {
                DialogResult result = MessageBox.Show(this, "Would you like to include synchronized webcam video in this measurement recording?", "Webcam Video Recording", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (result == DialogResult.Cancel)
                {
                    return null;
                }

                return result == DialogResult.Yes;
            }

            DialogResult continueResult = MessageBox.Show(this, "No webcam found." + Environment.NewLine + "Would you like to continue without video recording?", "Webcam Unavailable", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            return continueResult == DialogResult.Yes ? (bool?)false : null;
        }

        private void StartRecording(string samplePath, bool recordWebcam)
        {
            if (!IsConnectionEstablished())
            {
                AppendConnectionLog("Recording cannot start: NeuroSky is not connected.");
                UpdateRecordingButton();
                return;
            }

            bool useWebcam = recordWebcam && IsWebcamReady();
            if (recordWebcam && !useWebcam)
            {
                AppendConnectionLog("Webcam unavailable.");
            }

            string selectedVideoPath = null;
            if (useWebcam)
            {
                selectedVideoPath = SelectVideoRecordingFilePath(samplePath);
                if (string.IsNullOrWhiteSpace(selectedVideoPath))
                {
                    AppendConnectionLog("Recording cancelled: no video file selected.");
                    return;
                }
            }

            if (!IsConnectionEstablished())
            {
                AppendConnectionLog("Recording cancelled: NeuroSky connection was lost.");
                UpdateRecordingButton();
                return;
            }

            if (useWebcam && !IsWebcamReady())
            {
                useWebcam = false;
                selectedVideoPath = null;
                AppendConnectionLog("Webcam disconnected.");
            }

            ResetSense();
            Recorder newSampleWriter = null;
            VideoWriter newVideoWriter = null;
            double newVideoFrameRate = DefaultWebcamFrameRate;
            try
            {
                newSampleWriter = new Recorder(samplePath);
                if (useWebcam)
                {
                    try
                    {
                        newVideoWriter = CreateVideoWriter(selectedVideoPath, out newVideoFrameRate);
                    }
                    catch (InvalidOperationException ex)
                    {
                        bool webcamUnavailable = !IsWebcamReady() || string.Equals(ex.Message, "The webcam is not ready to initialize video recording.", StringComparison.Ordinal);
                        if (!webcamUnavailable)
                        {
                            throw;
                        }

                        useWebcam = false;
                        selectedVideoPath = null;
                        ReportWebcamNotice("Webcam disconnected.", ex);
                    }
                }

                long commonStartTimestamp = Stopwatch.GetTimestamp();
                lock (recordingLock)
                {
                    lock (videoLock)
                    {
                        if (recordingWriter != null || videoWriter != null)
                        {
                            throw new InvalidOperationException("A recording session is already active.");
                        }

                        Interlocked.Exchange(ref stopRequested, 0);
                        Interlocked.Exchange(ref logStop, 0);
                        Interlocked.Exchange(ref measurementStartTimestamp, commonStartTimestamp);
                        int generation = Interlocked.Increment(ref recordingGeneration);
                        recordingWriter = newSampleWriter;
                        newSampleWriter = null;
                        recordedSampleCount = 0;
                        videoWriter = newVideoWriter;
                        newVideoWriter = null;
                        videoRecordingFilePath = selectedVideoPath;
                        recordedVideoFrameCount = 0;
                        videoWriterFrameRate = newVideoFrameRate;
                        videoRecordingStartTimestamp = commonStartTimestamp;
                        activeRecordingGeneration = generation;
                    }
                }
            }
            catch (Exception ex)
            {
                if (newSampleWriter != null)
                {
                    try
                    {
                        newSampleWriter.Dispose();
                    }
                    catch
                    {
                    }
                }

                if (newVideoWriter != null)
                {
                    try
                    {
                        newVideoWriter.Release();
                        newVideoWriter.Dispose();
                    }
                    catch
                    {
                    }
                }

                DeleteFileNoThrow(samplePath);
                DeleteFileNoThrow(selectedVideoPath);
                ReportError("Could not start recording.", ex);
                UpdateRecordingButton();
                return;
            }

            UpdateRecordingButton();
            if (useWebcam)
            {
                AppendConnectionLog("Recording started | EGNS: " + GetLogFileName(samplePath) + " | Video: " + GetLogFileName(selectedVideoPath));
            }
            else
            {
                AppendConnectionLog("Recording started | EGNS: " + GetLogFileName(samplePath));
            }
        }

        private void RequestRecordingStop(bool writeLog)
        {
            if (!IsRecording())
            {
                return;
            }

            if (writeLog)
            {
                Interlocked.Exchange(ref logStop, 1);
            }

            Interlocked.Exchange(ref stopRequested, 1);
            OnUi(() =>
            {
                if (btnStart != null && !btnStart.IsDisposed)
                {
                    btnStart.Enabled = false;
                }
            });
        }

        private void CompleteRecordingStop(int generation)
        {
            if (Volatile.Read(ref stopRequested) == 0)
            {
                return;
            }

            if (generation != Volatile.Read(ref activeRecordingGeneration))
            {
                return;
            }

            bool writeLog = Interlocked.Exchange(ref logStop, 0) != 0;
            Interlocked.Exchange(ref stopRequested, 0);
            StopRecording(writeLog);
        }

        private void StopRecording(bool writeLog)
        {
            Recorder sampleWriterToClose = null;
            VideoWriter videoWriterToClose = null;
            string stoppedVideoPath = null;
            long stoppedSampleCount = 0;
            long stoppedVideoFrameCount = 0;
            Exception sampleCloseError = null;
            Exception videoCloseError = null;
            bool wasRecording;
            lock (recordingLock)
            {
                lock (videoLock)
                {
                    Interlocked.Exchange(ref stopRequested, 0);
                    Interlocked.Exchange(ref logStop, 0);
                    Interlocked.Increment(ref recordingGeneration);
                    wasRecording = recordingWriter != null || videoWriter != null;
                    sampleWriterToClose = recordingWriter;
                    stoppedSampleCount = recordedSampleCount;
                    videoWriterToClose = videoWriter;
                    stoppedVideoPath = videoRecordingFilePath;
                    stoppedVideoFrameCount = recordedVideoFrameCount;
                    recordingWriter = null;
                    recordedSampleCount = 0;
                    videoWriter = null;
                    videoRecordingFilePath = null;
                    recordedVideoFrameCount = 0;
                    videoRecordingStartTimestamp = 0;
                    videoWriterFrameRate = DefaultWebcamFrameRate;
                    activeRecordingGeneration = 0;
                    Interlocked.Exchange(ref measurementStartTimestamp, 0);
                }
            }

            if (sampleWriterToClose != null)
            {
                try
                {
                    sampleWriterToClose.Flush();
                    sampleWriterToClose.Dispose();
                }
                catch (Exception ex)
                {
                    sampleCloseError = ex;
                }
            }

            if (videoWriterToClose != null)
            {
                try
                {
                    videoWriterToClose.Release();
                    videoWriterToClose.Dispose();
                }
                catch (Exception ex)
                {
                    videoCloseError = ex;
                }
            }

            ResetSense();
            UpdateRecordingButton();
            OnUi(ResetClock);
            if (!wasRecording || !writeLog)
            {
                return;
            }

            AppendConnectionLog("Recording stopped | Samples: " + stoppedSampleCount.ToString(CultureInfo.InvariantCulture) + (string.IsNullOrWhiteSpace(stoppedVideoPath) ? string.Empty : " | Video frames: " + stoppedVideoFrameCount.ToString(CultureInfo.InvariantCulture)));
            if (sampleCloseError != null)
            {
                AppendConnectionLog("Could not close the EGNS file correctly.");
            }

            if (videoCloseError != null)
            {
                AppendConnectionLog("Could not close the video file correctly.");
            }
        }

        private void FlushRecordingWriter()
        {
            Exception flushError = null;
            lock (recordingLock)
            {
                if (recordingWriter == null)
                {
                    return;
                }

                try
                {
                    recordingWriter.Flush();
                }
                catch (Exception ex)
                {
                    flushError = ex;
                }
            }

            if (flushError != null)
            {
                StopRecording(false);
                AppendConnectionLog("Recording stopped: EGNS file save failed.");
            }
        }

        private bool IsRecording()
        {
            lock (recordingLock)
            {
                return recordingWriter != null;
            }
        }

        private bool IsVideoRecording()
        {
            lock (videoLock)
            {
                return videoWriter != null;
            }
        }

        private void UpdateRecordingButton()
        {
            OnUi(() =>
            {
                bool recording = IsRecording();
                SetBackground(recording ? Color.White : BackColor);
                UpdateStartButton(recording);
                btnStart.Enabled = recording || IsConnectionEstablished();
            });
        }

        private void UpdateStartButton(bool recording)
        {
            if (btnStart == null || btnStart.IsDisposed)
            {
                return;
            }

            btnStart.Text = recording ? "❚❚" : startText;
            btnStart.FillColor = recording ? ActiveButtonFillColor : startColor;
        }

        private void SyncRecording(ref int generation, List<short> samples, ref int charted, short[] block)
        {
            int current = Volatile.Read(ref recordingGeneration);
            if (current == generation)
            {
                return;
            }

            PublishBlocks(samples, ref charted, block, generation, true);
            generation = current;
        }

        private void PublishBlocks(List<short> samples, ref int charted, short[] block, int generation, bool final)
        {
            if (samples.Count < SamplingRate && !final)
            {
                return;
            }

            QueueRawSamples(samples, ref charted);
            while (samples.Count >= SamplingRate || (final && samples.Count > 0))
            {
                int count = Math.Min(SamplingRate, samples.Count);
                samples.CopyTo(0, block, 0, count);
                samples.RemoveRange(0, count);
                charted -= count;
                PublishBlock(block, count, generation);
                if (count == SamplingRate)
                {
                    CompleteRecordingStop(generation);
                }
            }
        }

        private void PublishBlock(short[] samples, int count, int generation)
        {
            long total = Interlocked.Add(ref totalSampleCount, count);
            long first = total - count + 1;
            long block = Interlocked.Increment(ref totalBlockCount);
            int attention = Volatile.Read(ref latestAttention);
            int meditation = Volatile.Read(ref latestMeditation);
            int artifact = Interlocked.Exchange(ref sampleArtifact, 0);
            if (count == SamplingRate)
            {
                QueueRmsStatistics(samples);
            }

            sampleLogBuilder.Clear();
            for (int i = 0; i < count; i++)
            {
                long number = first + i;
                double time = (number - 1) / (double)SamplingRate;
                sampleLogBuilder.Append(number).Append(';').Append(block).Append(';').Append(i + 1).Append(';').Append(time.ToString("0.000000", CultureInfo.InvariantCulture)).Append(";O");
                if (i == SamplingRate - 1)
                {
                    sampleLogBuilder.Append(';').Append(attention).Append(';').Append(meditation).Append(';').Append(artifact);
                }
                else
                {
                    sampleLogBuilder.Append(";;;");
                }

                sampleLogBuilder.AppendLine();
            }

            AppendSampleLogText(sampleLogBuilder.ToString());
        }

        private void ReportBlocks(int buffered, bool final, ref BlockReport report)
        {
            string marker;
            string message = report.Update(Interlocked.Read(ref totalSampleCount), buffered, final, out marker);
            if (message != null)
            {
                AppendConnectionLog(message, marker);
            }
        }

        private static string GetLogFileName(string path)
        {
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return "file";
            }

            const int maximumLength = 42;
            if (fileName.Length <= maximumLength)
            {
                return fileName;
            }

            string extension = Path.GetExtension(fileName);
            int tailLength = Math.Min(12, Math.Max(extension.Length + 4, 8));
            int headLength = maximumLength - tailLength - 3;
            return fileName.Substring(0, headLength) + "..." + fileName.Substring(fileName.Length - tailLength);
        }

        private static void DeleteFileNoThrow(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private void btnArtifact_Click(object sender, EventArgs e)
        {
            tglArtifact.Checked = !tglArtifact.Checked;
        }

        private void ArtifactToggle_CheckedChanged(object sender, EventArgs e)
        {
            artifactMarkersEnabled = tglArtifact.Checked;
            ChartHelper.SetArtifactMarkersVisible(chtRaw, artifactMarkers, artifactMarkersEnabled);
        }

        private void ProcessSample(short rawValue, int markerGeneration, double markerTime)
        {
            Exception error = null;
            lock (recordingLock)
            {
                try
                {
                    int quality = signalSeen ? Volatile.Read(ref signalLevel) : -1;
                    if (recordingWriter != null)
                    {
                        if (detectorGeneration != activeRecordingGeneration)
                        {
                            detector.Reset();
                            detectorGeneration = activeRecordingGeneration;
                        }

                        recordingWriter.Sample(rawValue, Volatile.Read(ref latestAttention), Volatile.Read(ref latestMeditation), quality);
                        recordedSampleCount = recordingWriter.Count;
                    }

                    int strength;
                    if (detector.Process(rawValue, quality <= 0, out strength))
                    {
                        if (recordingWriter != null)
                            recordingWriter.Event(strength, EventSource.Software, quality);
                        PublishEvent(strength, markerGeneration, markerTime);
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            }

            if (error != null)
            {
                StopRecording(false);
                ReportError("Recording stopped: EEG or event data could not be saved.", error);
            }
        }

        private void PublishEvent(int value, int markerGeneration, double markerTime)
        {
            int artifactStrength = Math.Max(0, Math.Min(MaxArtifactStrength, value));
            if (artifactStrength <= 0)
            {
                return;
            }

            UpdateMaximum(ref sampleArtifact, artifactStrength);
            UpdateMaximum(ref displayArtifact, artifactStrength);
            long holdTicks = Stopwatch.Frequency * ArtifactHoldMs / 1000L;
            Interlocked.Exchange(ref artifactDisplayUntilTimestamp, Stopwatch.GetTimestamp() + holdTicks);
            QueueMarker(markerGeneration, markerTime);
        }

        private void SaveDeviceEvent(int strength)
        {
            Exception error = null;
            lock (recordingLock)
            {
                if (recordingWriter == null)
                    return;
                try
                {
                    recordingWriter.Event(strength, EventSource.Device, signalSeen ? Volatile.Read(ref signalLevel) : -1);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            }

            if (error != null)
            {
                StopRecording(false);
                ReportError("Recording stopped: device event data could not be saved.", error);
            }
        }

        private void QueueMarker(int generation, double markerTime)
        {
            lock (rawChartLock)
            {
                double time = Math.Max(0.0, Math.Min(SegmentDurationSeconds - 1.0 / SamplingRate, markerTime));
                artifactQueue.Enqueue(new ArtifactMarker { Generation = generation, TimeSeconds = time });
            }
        }

        private void ClearMarkers()
        {
            artifactMarkers.Clear();
            if (chtRaw == null || chtRaw.IsDisposed || chtRaw.ChartAreas.Count == 0)
            {
                return;
            }

            chtRaw.ChartAreas[0].AxisX.StripLines.Clear();
        }

        private VideoWriter CreateVideoWriter(string path, out double effectiveFrameRate)
        {
            OpenCvSharp.Size frameSize;
            double frameRate;
            lock (videoLock)
            {
                if (webcamCapture == null || !webcamCapture.IsOpened() || webcamFrameSize.Width <= 0 || webcamFrameSize.Height <= 0)
                {
                    throw new InvalidOperationException("The webcam is not ready to initialize video recording.");
                }

                frameSize = webcamFrameSize;
                frameRate = webcamFrameRate;
            }

            if (double.IsNaN(frameRate) || double.IsInfinity(frameRate) || frameRate <= 1.0 || frameRate > 120.0)
            {
                frameRate = DefaultWebcamFrameRate;
            }

            int codec = VideoWriter.FourCC('M', 'J', 'P', 'G');
            effectiveFrameRate = frameRate;
            VideoWriter writer = new VideoWriter(path, codec, effectiveFrameRate, frameSize, true);
            if (!writer.IsOpened())
            {
                writer.Dispose();
                throw new InvalidOperationException("The AVI video encoder could not be initialized.");
            }

            return writer;
        }

        private bool IsWebcamReady()
        {
            return Interlocked.CompareExchange(ref webcamReady, 0, 0) == 1;
        }

        private void SetWebcamReady(bool ready)
        {
            Interlocked.Exchange(ref webcamReady, ready ? 1 : 0);
            UpdateRecordingButton();
        }

        private void StartWebcamPreview()
        {
            if (closing)
            {
                return;
            }

            Task existingTask = webcamTask;
            if (existingTask != null && !existingTask.IsCompleted)
            {
                return;
            }

            CancellationTokenSource cancellation = new CancellationTokenSource();
            Interlocked.Exchange(ref webcamCancellation, cancellation);
            CancellationToken token = cancellation.Token;
            AppendConnectionLog("Checking webcam...");
            Task worker = Task.Run(() => WebcamLoop(token), token);
            webcamTask = worker;
            worker.ContinueWith(completedTask =>
            {
                if (completedTask.IsFaulted && completedTask.Exception != null)
                {
                    Exception error = completedTask.Exception.Flatten().InnerException;
                    ReportWebcamNotice("Camera preview stopped unexpectedly.", error);
                }

                SetWebcamReady(false);
                if (IsVideoRecording())
                {
                    StopRecording(!closing);
                }

                OnUi(() =>
                {
                    if (ReferenceEquals(webcamTask, worker))
                    {
                        webcamTask = null;
                    }
                });
                Interlocked.CompareExchange(ref webcamCancellation, null, cancellation);
                cancellation.Dispose();
            }, TaskScheduler.Default);
        }

        private void StopWebcamPreview(bool waitForExit)
        {
            CancellationTokenSource cancellation = Interlocked.CompareExchange(ref webcamCancellation, null, null);
            if (cancellation != null)
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (!waitForExit)
            {
                return;
            }

            Task task = webcamTask;
            if (task == null || task.IsCompleted)
            {
                return;
            }

            try
            {
                task.Wait(1500);
            }
            catch (AggregateException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void WebcamLoop(CancellationToken token)
        {
            VideoCapture capture = null;
            bool unexpectedFailure = false;
            try
            {
                capture = new VideoCapture(DefaultWebcamIndex);
                if (!capture.IsOpened())
                {
                    ReportWebcamNotice("No webcam found.", null);
                    return;
                }

                double frameRate = capture.Get(VideoCaptureProperties.Fps);
                if (double.IsNaN(frameRate) || double.IsInfinity(frameRate) || frameRate <= 1.0 || frameRate > 120.0)
                {
                    frameRate = DefaultWebcamFrameRate;
                }

                int width;
                int height;
                using (Mat frame = new Mat())
                {
                    if (!capture.Read(frame) || frame.Empty())
                    {
                        ReportWebcamNotice("Webcam found, but no video received.", null);
                        return;
                    }

                    width = frame.Width;
                    height = frame.Height;
                    lock (videoLock)
                    {
                        webcamCapture = capture;
                        webcamFrameRate = frameRate;
                        webcamFrameSize = new OpenCvSharp.Size(width, height);
                    }

                    SetWebcamReady(true);
                    AppendConnectionLog("Webcam ready | " + width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture) + " | " + frameRate.ToString("0.##", CultureInfo.InvariantCulture) + " FPS");
                    ProcessFrame(frame);
                    while (!token.IsCancellationRequested)
                    {
                        if (!capture.Read(frame) || frame.Empty())
                        {
                            if (token.WaitHandle.WaitOne(WebcamRetryMs))
                            {
                                break;
                            }

                            continue;
                        }

                        ProcessFrame(frame);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                unexpectedFailure = true;
                ReportWebcamNotice("Webcam stopped unexpectedly.", ex);
            }
            finally
            {
                SetWebcamReady(false);
                lock (videoLock)
                {
                    if (ReferenceEquals(webcamCapture, capture))
                    {
                        webcamCapture = null;
                    }
                }

                if (capture != null)
                {
                    try
                    {
                        capture.Release();
                        capture.Dispose();
                    }
                    catch
                    {
                    }
                }

                if (unexpectedFailure && IsVideoRecording())
                {
                    StopRecording(!closing);
                }
            }
        }

        private void ProcessFrame(Mat frame)
        {
            Exception videoWriteError = null;
            lock (videoLock)
            {
                if (videoWriter != null)
                {
                    try
                    {
                        if (frame.Width != webcamFrameSize.Width || frame.Height != webcamFrameSize.Height)
                        {
                            throw new InvalidOperationException("The webcam frame dimensions changed during an active recording session.");
                        }

                        long startTimestamp = videoRecordingStartTimestamp;
                        long nowTimestamp = Stopwatch.GetTimestamp();
                        double frameRate = videoWriterFrameRate;
                        double elapsedSeconds = Math.Max(0.0, (nowTimestamp - startTimestamp) / (double)Stopwatch.Frequency);
                        long targetFrameCount = (long)Math.Floor(elapsedSeconds * frameRate);
                        while (recordedVideoFrameCount < targetFrameCount)
                        {
                            videoWriter.Write(frame);
                            recordedVideoFrameCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        videoWriteError = ex;
                    }
                }
            }

            if (videoWriteError != null)
            {
                StopRecording(false);
                AppendConnectionLog("Recording stopped: video could not be saved.");
            }

            ShowPreview(frame);
        }

        private void ShowPreview(Mat frame)
        {
            if (closing || Interlocked.Exchange(ref previewPending, 1) == 1)
                return;
            try
            {
                Interlocked.Exchange(ref preview, BitmapConverter.ToBitmap(frame))?.Dispose();
                if (closing || IsDisposed || Disposing || !IsHandleCreated)
                {
                    Interlocked.Exchange(ref preview, null)?.Dispose();
                    Interlocked.Exchange(ref previewPending, 0);
                    return;
                }

                BeginInvoke((Action)(() =>
                {
                    Bitmap image = Interlocked.Exchange(ref preview, null);
                    try
                    {
                        if (image == null)
                            return;
                        if (closing || picVideo.IsDisposed)
                        {
                            image.Dispose();
                            return;
                        }

                        Image old = picVideo.Image;
                        picVideo.Image = image;
                        old?.Dispose();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref previewPending, 0);
                    }
                }));
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref preview, null)?.Dispose();
                Interlocked.Exchange(ref previewPending, 0);
                if (!(ex is InvalidOperationException) && !closing)
                    ReportWebcamNotice("Webcam preview unavailable.", ex);
            }
        }

        private void ClearPreview()
        {
            if (picVideo == null || picVideo.IsDisposed || picVideo.Image == null)
            {
                return;
            }

            Image image = picVideo.Image;
            picVideo.Image = null;
            image.Dispose();
        }

        private void ReportWebcamNotice(string context, Exception ex)
        {
            string exceptionType = ex == null ? string.Empty : ex.GetType().FullName;
            string exceptionMessage = ex == null ? string.Empty : ex.Message;
            string key = "webcam|" + context + "|" + exceptionType + "|" + exceptionMessage;
            lock (errorLock)
            {
                if (!reportedErrors.Add(key))
                {
                    return;
                }
            }

            AppendConnectionLog(context);
        }

        private void UiTick(object sender, EventArgs e)
        {
            DrainRaw();
            DrainRmsQueue();
            int attention;
            int meditation;
            int artifact;
            attention = Volatile.Read(ref latestAttention);
            meditation = Volatile.Read(ref latestMeditation);
            long artifactVisibleUntil = Interlocked.Read(ref artifactDisplayUntilTimestamp);
            if (artifactVisibleUntil > 0 && Stopwatch.GetTimestamp() <= artifactVisibleUntil)
            {
                artifact = Volatile.Read(ref displayArtifact);
            }
            else
            {
                artifact = 0;
                Interlocked.Exchange(ref displayArtifact, 0);
                Interlocked.Exchange(ref artifactDisplayUntilTimestamp, 0);
            }

            int attentionValue = Math.Max(0, Math.Min(ESenseMaximum, attention));
            int meditationValue = Math.Max(0, Math.Min(ESenseMaximum, meditation));
            int artifactValue = Math.Max(0, Math.Min(MaxArtifactStrength, artifact));
            if (prgAttention != null && !prgAttention.IsDisposed && prgAttention.Value != attentionValue)
            {
                prgAttention.Value = attentionValue;
            }

            if (prgMeditation != null && !prgMeditation.IsDisposed && prgMeditation.Value != meditationValue)
            {
                prgMeditation.Value = meditationValue;
            }

            if (prgArtifact != null && !prgArtifact.IsDisposed && prgArtifact.Value != artifactValue)
            {
                prgArtifact.Value = artifactValue;
            }

            UpdateClock();
        }

        private void UpdateClock()
        {
            if (txtElapsedTime == null || txtElapsedTime.IsDisposed)
            {
                return;
            }

            long startTimestamp = Interlocked.Read(ref measurementStartTimestamp);
            if (startTimestamp <= 0)
            {
                lastElapsedSecond = -1;
                if (!string.Equals(lastElapsedTimeText, "00:00:00", StringComparison.Ordinal))
                {
                    lastElapsedTimeText = "00:00:00";
                    txtElapsedTime.Text = lastElapsedTimeText;
                }

                return;
            }

            long elapsedTimestamp = Stopwatch.GetTimestamp() - startTimestamp;
            if (elapsedTimestamp < 0)
            {
                elapsedTimestamp = 0;
            }

            long wholeSeconds = (long)(elapsedTimestamp / (double)Stopwatch.Frequency);
            if (wholeSeconds == lastElapsedSecond)
            {
                return;
            }

            lastElapsedSecond = wholeSeconds;
            long hours = wholeSeconds / 3600;
            long minutes = (wholeSeconds % 3600) / 60;
            long seconds = wholeSeconds % 60;
            string text = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", hours, minutes, seconds);
            if (!string.Equals(lastElapsedTimeText, text, StringComparison.Ordinal))
            {
                lastElapsedTimeText = text;
                txtElapsedTime.Text = text;
            }
        }

        private void ResetClock()
        {
            lastElapsedSecond = -1;
            lastElapsedTimeText = "00:00:00";
            if (txtElapsedTime == null || txtElapsedTime.IsDisposed)
            {
                return;
            }

            txtElapsedTime.Text = lastElapsedTimeText;
        }

        private void SetupRawOptions()
        {
            cmbUnit.SelectedIndexChanged -= cmbUnit_SelectedIndexChanged;
            cmbFeature.SelectedIndexChanged -= cmbFeature_SelectedIndexChanged;
            cmbUnit.SelectedIndex = 1;
            UnitConversion = true;
            cmbFeature.SelectedIndex = 0;
            FeatureMode = 0;
            cmbUnit.SelectedIndexChanged += cmbUnit_SelectedIndexChanged;
            cmbFeature.SelectedIndexChanged += cmbFeature_SelectedIndexChanged;
        }

        private void cmbUnit_SelectedIndexChanged(object sender, EventArgs e)
        {
            UnitConversion = cmbUnit.SelectedIndex == 1;
            UpdateRawChartAxisTitle();
            RefreshRawChartDisplayMode();
        }

        private void cmbFeature_SelectedIndexChanged(object sender, EventArgs e)
        {
            FeatureMode = cmbFeature.SelectedIndex;
            UpdateRawChartAxisTitle();
            RefreshRawChartDisplayMode();
        }

        private void SetBackground(Color background)
        {
            if ((chtRaw == null || chtRaw.IsDisposed) && (chtRMS == null || chtRMS.IsDisposed))
            {
                return;
            }

            int argb = background.ToArgb();
            if (backgroundReady && backgroundArgb == argb)
            {
                return;
            }

            backgroundReady = true;
            backgroundArgb = argb;
            ChartHelper.SetBackground(background, chtRMS, chtRaw, chtRMS);
        }

        private void SetupRawChart()
        {
            if (chtRaw == null || chtRaw.IsDisposed)
            {
                return;
            }

            if (chtRaw.ChartAreas.Count == 0)
            {
                chtRaw.ChartAreas.Add(new ChartArea("RawArea"));
            }

            ChartArea area = chtRaw.ChartAreas[0];
            area.Position.Auto = true;
            area.AxisX.Minimum = 0;
            area.AxisX.Maximum = SegmentDurationSeconds;
            area.AxisX.Interval = 5;
            area.AxisX.Title = "Time [s]";
            area.AxisX.LabelStyle.Format = "0";
            area.AxisX.CustomLabels.Clear();
            for (int second = 5; second <= 60; second += 5)
            {
                double from = second == 60 ? 59.0 : second - 2.5;
                double to = second == 60 ? 61.0 : second + 2.5;
                ChartHelper.AddSecondAxisLabel(area.AxisX, second, from, to);
            }

            area.AxisY.Title = GetRawChartAxisTitle();
            area.AxisY.LabelStyle.Font = new Font("Calibri", 8f);
            area.AxisY.LabelStyle.Format = "0";
            area.AxisY.TitleFont = new Font("Calibri", 8.0f, FontStyle.Regular);
            area.AxisY.TitleAlignment = StringAlignment.Center;
            area.AxisY.IsStartedFromZero = false;
            area.AxisX.MajorGrid.LineColor = Color.LightGray;
            area.AxisY.MajorGrid.LineColor = Color.LightGray;
            area.ShadowColor = Color.Transparent;
            if (chtRaw.Series.Count == 0)
            {
                Series createdSeries = new Series("Raw");
                createdSeries.ChartArea = area.Name;
                chtRaw.Series.Add(createdSeries);
            }

            Series rawSeries = chtRaw.Series[0];
            rawSeries.ChartType = SeriesChartType.FastLine;
            rawSeries.MarkerStyle = MarkerStyle.None;
            rawSeries.XValueType = ChartValueType.Double;
            rawSeries.YValueType = ChartValueType.Double;
            rawSeries.IsXValueIndexed = false;
            rawSeries.Points.Clear();
            ClearMarkers();
            foreach (Legend legend in chtRaw.Legends)
            {
                legend.Position.Auto = true;
                legend.DockedToChartArea = area.Name;
                legend.IsDockedInsideChartArea = false;
                legend.Docking = Docking.Top;
                legend.Alignment = StringAlignment.Far;
                legend.LegendStyle = LegendStyle.Row;
            }

            chtRaw.AntiAliasing = AntiAliasingStyles.None;
        }

        private string GetRawChartAxisTitle()
        {
            string unit = cmbUnit.SelectedIndex == 0 ? "ADC" : "µV";
            string feature = cmbFeature.SelectedIndex == 1 ? "Pow" : "Amp";
            return feature + " [" + unit + "]";
        }

        private void UpdateRawChartAxisTitle()
        {
            if (chtRaw != null && !chtRaw.IsDisposed && chtRaw.ChartAreas.Count > 0)
            {
                chtRaw.ChartAreas[0].AxisY.Title = GetRawChartAxisTitle();
            }

            UpdateRmsAxisTitle();
        }

        private void RefreshRawChartDisplayMode()
        {
            lock (rawChartLock)
            {
                rawChartGeneration++;
                rawChartQueue.Clear();
                artifactQueue.Clear();
                rawChartClearRequested = true;
                rmsGeneration++;
                rmsQueue.Clear();
                rmsClearRequested = true;
            }
        }

        private void ResetRawAxis()
        {
            rawYAxisLastUpdatedSecond = -1;
            ChartHelper.ResetYAxis(chtRaw);
        }

        private void ResetRawChart()
        {
            lock (rawChartLock)
            {
                chartIndex = 0;
                rawChartGeneration++;
                rawChartQueue.Clear();
                artifactQueue.Clear();
                rawChartClearRequested = true;
                rmsSecondIndex = 0;
                rmsGeneration++;
                rmsQueue.Clear();
                rmsClearRequested = true;
            }
        }

        private void GetChartPosition(int pendingSampleOffset, out int generation, out double timeSeconds)
        {
            lock (rawChartLock)
            {
                long absoluteSampleIndex = (long)chartIndex + Math.Max(0, pendingSampleOffset);
                int generationOffset = (int)(absoluteSampleIndex / ChartSegmentSampleCount);
                int sampleIndex = (int)(absoluteSampleIndex % ChartSegmentSampleCount);
                generation = rawChartGeneration + generationOffset;
                timeSeconds = sampleIndex / (double)SamplingRate;
            }
        }

        private void QueueRawSamples(IList<short> rawValues, ref int startIndex)
        {
            if (rawValues == null)
            {
                throw new ArgumentNullException(nameof(rawValues));
            }

            int endIndex = rawValues.Count;
            if (startIndex < 0)
            {
                startIndex = 0;
            }

            if (startIndex >= endIndex)
            {
                return;
            }

            lock (rawChartLock)
            {
                bool unitConversion = UnitConversion;
                bool powerMode = FeatureMode == 1;
                for (int i = startIndex; i < endIndex; i++)
                {
                    bool clearBeforeAdding = false;
                    if (chartIndex >= ChartSegmentSampleCount)
                    {
                        chartIndex = 0;
                        rawChartGeneration++;
                        clearBeforeAdding = true;
                    }

                    int sampleIndex = chartIndex++;
                    if (sampleIndex % ChartBatchSize != 0)
                    {
                        continue;
                    }

                    rawChartQueue.Enqueue(new RawChartPoint { Generation = rawChartGeneration, ClearBeforeAdding = clearBeforeAdding, TimeSeconds = sampleIndex / (double)SamplingRate, Value = SignalMath.FeatureValue(SignalMath.ToSelectedUnit(rawValues[i], unitConversion), powerMode) });
                }
            }

            startIndex = endIndex;
        }

        private void DrainRaw()
        {
            if (chtRaw == null || chtRaw.IsDisposed || chtRaw.Series.Count == 0)
            {
                return;
            }

            bool clearRequested;
            rawBuffer.Clear();
            artifactBuffer.Clear();
            lock (rawChartLock)
            {
                clearRequested = rawChartClearRequested;
                rawChartClearRequested = false;
                while (rawChartQueue.Count > 0)
                {
                    rawBuffer.Add(rawChartQueue.Dequeue());
                }

                while (artifactQueue.Count > 0)
                {
                    artifactBuffer.Add(artifactQueue.Dequeue());
                }
            }

            if (!clearRequested && rawBuffer.Count == 0 && artifactBuffer.Count == 0)
            {
                return;
            }

            Series rawSeries = chtRaw.Series[0];
            DataPointCollection points = rawSeries.Points;
            int currentGeneration = Volatile.Read(ref rawChartGeneration);
            points.SuspendUpdates();
            try
            {
                if (clearRequested)
                {
                    points.Clear();
                    ClearMarkers();
                    ResetRawAxis();
                }

                for (int i = 0; i < rawBuffer.Count; i++)
                {
                    RawChartPoint point = rawBuffer[i];
                    if (point.Generation != currentGeneration)
                    {
                        continue;
                    }

                    if (point.ClearBeforeAdding)
                    {
                        points.Clear();
                        ClearMarkers();
                        ResetRawAxis();
                    }

                    points.AddXY(point.TimeSeconds, point.Value);
                }
            }
            finally
            {
                points.ResumeUpdates();
            }

            for (int i = 0; i < artifactBuffer.Count; i++)
            {
                ArtifactMarker marker = artifactBuffer[i];
                if (marker.Generation != currentGeneration)
                {
                    continue;
                }

                ChartHelper.AddArtifactMarker(chtRaw, artifactMarkers, artifactMarkersEnabled, marker.TimeSeconds);
            }

            if (points.Count > 0)
            {
                int latestSecond = (int)Math.Floor(points[points.Count - 1].XValue);
                if (latestSecond != rawYAxisLastUpdatedSecond)
                {
                    rawYAxisLastUpdatedSecond = latestSecond;
                    ChartHelper.UpdateRobustYAxis(chtRaw, FeatureMode == 1);
                }
            }
        }

        private void SetupRmsChart()
        {
            if (chtRMS == null || chtRMS.IsDisposed)
            {
                return;
            }

            if (chtRMS.ChartAreas.Count == 0)
            {
                chtRMS.ChartAreas.Add(new ChartArea("RmsArea"));
            }

            Color statisticsBackColor = chtRMS.Parent != null ? chtRMS.Parent.BackColor : BackColor;
            ChartArea area = chtRMS.ChartAreas[0];
            area.Name = "RmsArea";
            area.BackColor = statisticsBackColor;
            area.BackSecondaryColor = statisticsBackColor;
            area.BorderColor = statisticsBackColor;
            area.BorderDashStyle = ChartDashStyle.NotSet;
            area.BorderWidth = 0;
            area.AxisX.Minimum = 0.5;
            area.AxisX.Maximum = SegmentDurationSeconds + 0.5;
            area.AxisX.Interval = 1;
            area.AxisX.IntervalOffset = 0.0;
            area.AxisX.LabelStyle.Interval = 1;
            area.AxisX.LabelStyle.IntervalOffset = 0.0;
            area.AxisX.LabelStyle.Format = "0";
            area.AxisX.CustomLabels.Clear();
            for (int second = 1; second <= SegmentDurationSeconds; second++)
            {
                ChartHelper.AddSecondAxisLabel(area.AxisX, second, second - 0.5, second + 0.5);
            }

            area.AxisX.MajorGrid.Interval = 1;
            area.AxisX.MajorGrid.IntervalOffset = 0.0;
            area.AxisX.MajorTickMark.Interval = 1;
            area.AxisX.MajorTickMark.IntervalOffset = 0.0;
            area.AxisX.Title = "Time [s]";
            area.AxisX.TitleFont = new Font("Tahoma", 8.25f, FontStyle.Bold);
            area.AxisX.TitleForeColor = StatisticsDarkColor;
            area.AxisX.LabelStyle.Font = new Font("Tahoma", 8.0f, FontStyle.Regular);
            area.AxisX.LabelStyle.ForeColor = StatisticsDarkColor;
            area.AxisX.LineColor = StatisticsDarkColor;
            area.AxisX.MajorGrid.LineColor = StatisticsGridColor;
            area.AxisX.MajorGrid.LineDashStyle = ChartDashStyle.Dot;
            area.AxisX.ScaleView.Size = StatisticsVisibleSeconds;
            area.AxisX.ScaleView.Position = 0.5;
            area.AxisX.ScaleView.Zoomable = false;
            area.AxisX.ScrollBar.Enabled = true;
            area.AxisX.ScrollBar.IsPositionedInside = false;
            area.AxisX.ScrollBar.ButtonStyle = ScrollBarButtonStyles.SmallScroll;
            area.AxisX.ScrollBar.Size = 12;
            area.AxisX.ScrollBar.BackColor = statisticsBackColor;
            area.AxisX.ScrollBar.ButtonColor = StatisticsDarkColor;
            area.AxisX.ScrollBar.LineColor = statisticsBackColor;
            area.AxisY.Title = GetRawChartAxisTitle();
            area.AxisY.TitleFont = new Font("Tahoma", 8.25f, FontStyle.Bold);
            area.AxisY.TitleForeColor = StatisticsDarkColor;
            area.AxisY.LabelStyle.Font = new Font("Tahoma", 8.0f, FontStyle.Regular);
            area.AxisY.LabelStyle.ForeColor = StatisticsDarkColor;
            area.AxisY.LabelStyle.Format = "0";
            area.AxisY.LineColor = StatisticsDarkColor;
            area.AxisY.IsStartedFromZero = true;
            area.AxisY.Minimum = 0.0;
            area.AxisY.MajorGrid.LineColor = StatisticsGridColor;
            area.AxisY.MajorGrid.LineDashStyle = ChartDashStyle.Dot;
            area.ShadowColor = Color.Transparent;
            area.Position.Auto = true;
            area.InnerPlotPosition.Auto = false;
            area.InnerPlotPosition.X = 9.0f;
            area.InnerPlotPosition.Y = 12.0f;
            area.InnerPlotPosition.Width = 88.0f;
            area.InnerPlotPosition.Height = 64.0f;
            chtRMS.BackColor = statisticsBackColor;
            chtRMS.BackSecondaryColor = statisticsBackColor;
            chtRMS.BorderlineColor = statisticsBackColor;
            chtRMS.BorderlineDashStyle = ChartDashStyle.NotSet;
            chtRMS.BorderlineWidth = 0;
            chtRMS.BorderSkin.BackColor = statisticsBackColor;
            chtRMS.BorderSkin.PageColor = statisticsBackColor;
            chtRMS.BorderSkin.SkinStyle = BorderSkinStyle.None;
            chtRMS.Palette = ChartColorPalette.None;
            chtRMS.AntiAliasing = AntiAliasingStyles.All;
            chtRMS.TextAntiAliasingQuality = TextAntiAliasingQuality.High;
            chtRMS.Series.Clear();
            Series rmsSeries = new Series("RMS")
            {
                ChartArea = area.Name,
                ChartType = SeriesChartType.Column,
                XValueType = ChartValueType.Int32,
                YValueType = ChartValueType.Int32,
                IsXValueIndexed = false,
                Color = StatisticsDarkColor,
                BorderColor = StatisticsDarkColor,
                BorderWidth = 0,
                IsValueShownAsLabel = true,
                Font = new Font("Tahoma", 8.0f, FontStyle.Bold),
                LabelForeColor = StatisticsDarkColor
            };
            rmsSeries["PointWidth"] = "0.62";
            rmsSeries["LabelStyle"] = "Top";
            rmsSeries.SmartLabelStyle.Enabled = true;
            rmsSeries.SmartLabelStyle.AllowOutsidePlotArea = LabelOutsidePlotAreaStyle.Yes;
            rmsSeries.SmartLabelStyle.MovingDirection = LabelAlignmentStyles.Top | LabelAlignmentStyles.Left | LabelAlignmentStyles.Right;
            chtRMS.Series.Add(rmsSeries);
            chtRMS.Legends.Clear();
            chtRMS.Titles.Clear();
            Title title = new Title("Raw RMS", Docking.Top, new Font("Tahoma", 10.5f, FontStyle.Bold), StatisticsDarkColor);
            title.BackColor = Color.Transparent;
            title.Visible = false;
            title.DockedToChartArea = area.Name;
            title.IsDockedInsideChartArea = false;
            title.Alignment = ContentAlignment.MiddleCenter;
            chtRMS.Titles.Add(title);
        }

        private void UpdateRmsAxisTitle()
        {
            if (chtRMS == null || chtRMS.IsDisposed || chtRMS.ChartAreas.Count == 0)
            {
                return;
            }

            chtRMS.ChartAreas[0].AxisY.Title = GetRawChartAxisTitle();
            if (chtRMS.Titles.Count > 0)
            {
                chtRMS.Titles[0].Text = "Raw RMS";
            }
        }

        private void UpdateRmsTitleVisibility()
        {
            if (chtRMS == null || chtRMS.IsDisposed || chtRMS.Titles.Count == 0)
            {
                return;
            }

            bool visible = chtRMS.Series.Count > 0 && chtRMS.Series[0].Points.Count > 0;
            chtRMS.Titles[0].Visible = visible;
        }

        private void QueueRmsStatistics(IList<short> rawValues)
        {
            if (rawValues == null || rawValues.Count < SamplingRate)
            {
                return;
            }

            bool unitConversion = UnitConversion;
            bool powerMode = FeatureMode == 1;
            double sumSquares = 0.0;
            for (int i = 0; i < SamplingRate; i++)
            {
                double amplitude = SignalMath.ToSelectedUnit(rawValues[i], unitConversion);
                sumSquares += amplitude * amplitude;
            }

            double average = sumSquares / SamplingRate;
            double rms = powerMode ? average : Math.Sqrt(average);
            lock (rawChartLock)
            {
                bool clearBeforeAdding = false;
                if (rmsSecondIndex >= SegmentDurationSeconds)
                {
                    rmsSecondIndex = 0;
                    rmsGeneration++;
                    clearBeforeAdding = true;
                }

                int second = ++rmsSecondIndex;
                rmsQueue.Enqueue(new RmsChartPoint { Generation = rmsGeneration, ClearBeforeAdding = clearBeforeAdding, TimeSeconds = second, Rms = rms });
            }
        }

        private void DrainRmsQueue()
        {
            if (chtRMS == null || chtRMS.IsDisposed || chtRMS.Series.Count < 1)
            {
                return;
            }

            bool clearRequested;
            rmsDrainBuffer.Clear();
            lock (rawChartLock)
            {
                clearRequested = rmsClearRequested;
                rmsClearRequested = false;
                while (rmsQueue.Count > 0)
                {
                    rmsDrainBuffer.Add(rmsQueue.Dequeue());
                }
            }

            if (!clearRequested && rmsDrainBuffer.Count == 0)
            {
                return;
            }

            DataPointCollection rmsPoints = chtRMS.Series[0].Points;
            int currentGeneration = Volatile.Read(ref rmsGeneration);
            if (clearRequested)
            {
                rmsPoints.Clear();
            }

            for (int i = 0; i < rmsDrainBuffer.Count; i++)
            {
                RmsChartPoint point = rmsDrainBuffer[i];
                if (point.Generation != currentGeneration)
                {
                    continue;
                }

                if (point.ClearBeforeAdding)
                {
                    rmsPoints.Clear();
                }

                int second = Math.Max(1, (int)Math.Round(point.TimeSeconds, MidpointRounding.AwayFromZero));
                int rmsInteger = Math.Max(0, (int)Math.Round(point.Rms, MidpointRounding.AwayFromZero));
                int rmsIndex = rmsPoints.AddXY(second, rmsInteger);
                rmsPoints[rmsIndex].Label = ChartHelper.FormatStatisticValue(rmsInteger);
                ChartHelper.ScrollRmsToLatest(chtRMS, point.TimeSeconds, SegmentDurationSeconds, StatisticsVisibleSeconds);
            }

            ChartHelper.UpdateRmsYAxis(chtRMS);
            UpdateRmsTitleVisibility();
            chtRMS.Invalidate();
        }

        private void Chart_MouseClick(object sender, MouseEventArgs e)
        {
            ChartHelper.OpenEnlargedChart(this, sender, e, ChartTitle, 100);
        }

        private void BindZoom()
        {
            ChartHelper.RegisterZoomHandlers(Chart_MouseClick, true, chtRaw);
        }

        private void UnbindZoom()
        {
            ChartHelper.UnregisterZoomHandlers(Chart_MouseClick, chtRaw);
        }

        private string ChartTitle(Chart chart)
        {
            if (ReferenceEquals(chart, chtRaw))
            {
                return "Raw Window";
            }

            if (ReferenceEquals(chart, chtRMS))
            {
                return "RMS Window";
            }

            return "Chart Window";
        }

        private void ClearSampleLog()
        {
            SetSampleLogText(SampleLogHeader + Environment.NewLine);
        }

        private void SetSampleLogText(string text)
        {
            OnUi(() =>
            {
                if (txtSamples == null || txtSamples.IsDisposed)
                {
                    return;
                }

                txtSamples.MaxLength = int.MaxValue;
                txtSamples.Text = text ?? string.Empty;
                txtSamples.SelectionStart = txtSamples.TextLength;
                txtSamples.SelectionLength = 0;
                txtSamples.ScrollToCaret();
            });
        }

        private void AppendSampleLogText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            OnUi(() =>
            {
                if (txtSamples == null || txtSamples.IsDisposed)
                {
                    return;
                }

                txtSamples.MaxLength = int.MaxValue;
                txtSamples.AppendText(text);
                txtSamples.SelectionStart = txtSamples.TextLength;
                txtSamples.SelectionLength = 0;
                txtSamples.ScrollToCaret();
            });
        }

        private void AppendText(Guna.UI2.WinForms.Guna2TextBox textBox, string text, int maximumCharacters)
        {
            OnUi(() =>
            {
                if (textBox == null || textBox.IsDisposed)
                    return;
                int overflow = textBox.TextLength + text.Length - maximumCharacters;
                if (overflow > 0)
                {
                    int count = Math.Min(Math.Max(overflow, maximumCharacters / 10), textBox.TextLength);
                    textBox.Select(0, count);
                    textBox.SelectedText = string.Empty;
                }

                textBox.AppendText(text);
                textBox.SelectionStart = textBox.TextLength;
                textBox.ScrollToCaret();
            });
        }

        private void AppendConnectionLog(string message, string marker = null)
        {
            string prefix = string.IsNullOrWhiteSpace(marker) ? string.Empty : marker + " ";
            string line = prefix + "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + Environment.NewLine;
            AppendText(txtLog, line, LogLimit);
        }

        private void ReportError(string context, Exception ex)
        {
            if (ex == null)
            {
                return;
            }

            string key = context + "|" + ex.GetType().FullName + "|" + ex.Message;
            lock (errorLock)
            {
                if (!reportedErrors.Add(key))
                {
                    return;
                }
            }

            AppendConnectionLog(context);
            OnUi(() =>
            {
                if (!IsDisposed && !Disposing)
                {
                    MessageBox.Show(this, context + Environment.NewLine + Environment.NewLine + "Technical details: " + ex.Message, "Acquisition Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            });
        }

        private void OnUi(Action action)
        {
            if (closing || IsDisposed || Disposing)
                return;
            if (Thread.CurrentThread.ManagedThreadId == uiThread)
            {
                action();
                return;
            }

            if (!IsHandleCreated)
                return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (!closing && !IsDisposed && !Disposing)
                        action();
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
