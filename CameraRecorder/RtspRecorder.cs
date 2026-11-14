using CameraRecorder.RTSP;
using CameraRecorder.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CameraRecorder;

public class RtspRecorder
{
    public IH26xDecoder? H26XDecoder { get; init; }
    public IScreenshotCapturer? ScreenshotCapturer { get; init; }

    private readonly ILogger<RtspRecorder> _logger;
    private readonly RTSPClient _client;
    private readonly IOptions<CameraRecorderSettings> _options;
    private readonly RingBufferStorage _bufferVideoStorage;
    private readonly IFramesDumper _framesDumper;
    private const string ProfileH264 = "H264";
    private const string ProfileH265 = "H265";
    private const string ProfilePCMU = "PCMU";

    private bool _isRecording;

    /// <summary>
    /// Событие: запись началась (при переходе из состояния ожидания)
    /// </summary>
    public event Action? RecordingStarted;

    /// <summary>
    /// Событие: запись остановлена (при переходе из состояния записи)
    /// </summary>
    public event Action? RecordingStopped;

    /// <summary>
    /// Событие: изменилась длительность записи (вызывается ~раз в секунду)
    /// </summary>
    public event Action<TimeSpan>? RecordingDurationChanged;

    /// <summary>
    /// Текущая длительность записи. Если запись не идёт — TimeSpan.Zero.
    /// </summary>
    public TimeSpan RecordingDuration =>
        _isRecording ? _bufferVideoStorage.CurrentBufferDuration : TimeSpan.Zero;

    /// <summary>
    /// Ведется ли сейчас запись
    /// </summary>
    public bool IsRecording => _isRecording;

    public bool StreamingFinished { get { return _client.StreamingFinished; } }
    public RtspRecorder(ILogger<RtspRecorder> logger,
        RTSPClient client,
        RingBufferStorage bufferVideoStorage,
        IFramesDumper framesDumper,
        IH26xDecoder? h26XDecoder,
        IOptions<CameraRecorderSettings> options,
        IScreenshotCapturer? screenshotCapturer = null)
    {
        _client = client;
        H26XDecoder = h26XDecoder;
        _options = options;
        _bufferVideoStorage = bufferVideoStorage;
        _framesDumper = framesDumper;
        _logger = logger;
        ScreenshotCapturer = screenshotCapturer;


        client.SetupAudioPayload(ProfilePCMU, ReceiveAudioPCMx);
        client.SetupVideoPayload(ProfileH265, ReceivedVideoData_H265);
        client.SetupVideoPayload(ProfileH264, ReceivedVideoData_H264);

        _client.SetupMessageCompleted += (_, _) =>
        {
            _logger.LogInformation("Setup Completed");
            _client.Play();
        };
    }

    public void Stop()
    {
        _client.Stop();
    }

    public void StartRecord()
    {
        if (!_isRecording)
        {
            _isRecording = true;
            _bufferVideoStorage.StartRecord();
            //_logger.LogInformation("Запись началась");
            RecordingStarted?.Invoke();
            ScreenshotCapturer?.OnRecordStarted(DateTime.Now);
        }
    }

    public void StopRecord(DateTime? lastMotionTime = null)
    {
        if (_isRecording)
        {
            _isRecording = false;
            DateTime toTime = lastMotionTime.HasValue ? lastMotionTime.Value.AddSeconds(_options.Value.PostMotionDurationSec) : DateTime.Now;

            var frames = _bufferVideoStorage.DumpAndStopRecord(toTime);
            _framesDumper.ProcessFrames(frames.videoFrames, frames.audioFrames);
            //_logger.LogInformation("Запись остановлена");
            RecordingStopped?.Invoke();
            RecordingDurationChanged?.Invoke(TimeSpan.Zero);
            ScreenshotCapturer?.OnRecordStopped();
        }
    }
    void ReceiveAudioPCMx(RTSPClient client, SimpleDataEventArgs dataArgs)
    {
        foreach (var data in dataArgs.Data)
        {
            _bufferVideoStorage?.AddAudioFrame(data, dataArgs.RtpTimestamp);
        }
    }
    void ReceivedVideoData_H264(RTSPClient client, SimpleDataEventArgs dataArgs)
    {
        foreach (var nalUnitMem in dataArgs.Data)
        {
            var nalUnit = nalUnitMem.Span;
            if (nalUnit.Length > 5)
            {
                var nal_unit_type = (NalUnitType)(nalUnit[4] & 0x1F);
                //var unit = nalUnitMem.Slice(5);
                _bufferVideoStorage.AddVideoFrame(nalUnitMem, nal_unit_type, dataArgs.RtpTimestamp);
                H26XDecoder?.DecodeFrame(nalUnitMem.ToArray(), (long)dataArgs.RtpTimestamp, nal_unit_type);
                _logger.LogDebug("NAL Type = {nal_unit_type}", nal_unit_type);
            }
        }
    }

    TimeSpan lastDuration = TimeSpan.Zero;
    async void ReceivedVideoData_H265(RTSPClient client, SimpleDataEventArgs dataArgs)
    {
        foreach (var nalUnitMem in dataArgs.Data)
        {
            var nalUnit = nalUnitMem.Span;
            if (nalUnit.Length > 5)
            {
                var nal_unit_type = (NalUnitType)((nalUnit[4] >> 1) & 0x3F);
                //var unit = nalUnitMem.Slice(4);
                _bufferVideoStorage.AddVideoFrame(nalUnitMem, nal_unit_type, dataArgs.RtpTimestamp);
                H26XDecoder?.DecodeFrame(nalUnit.ToArray(), 0L, nal_unit_type);
                _logger.LogDebug("NAL Type = {nal_unit_type}", nal_unit_type);

                if (_isRecording)
                {
                    var current = RecordingDuration;
                    if ((int)current.TotalSeconds != (int)lastDuration.TotalSeconds)
                    {
                        lastDuration = current;
                        RecordingDurationChanged?.Invoke(current);

                        if (current.TotalMinutes > 2)
                        {
                            var frames = _bufferVideoStorage.Dump();
                            _framesDumper.ProcessFrames(frames.videoFrames, frames.audioFrames);
                        }
                    }
                }

            }
        }
    }

    public void Start()
    {
        _client.Stop();
        if (!string.IsNullOrWhiteSpace(_options.Value.RtspMainStreamUrl))
        {
            _client.Connect(_options.Value.RtspMainStreamUrl, _options.Value.RtspLogin, _options.Value.RtspPassword, RTSPClient.RTP_TRANSPORT.TCP, RTSPClient.MEDIA_REQUEST.VIDEO_AND_AUDIO);
        }
    }
}
