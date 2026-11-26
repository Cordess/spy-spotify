using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EspionSpotify.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EspionSpotify.AudioSessions
{
    /// <summary>
    /// Captures the endpoint into a circular buffer that is shared by consecutive recorders.
    /// Every byte gets an absolute stream position. A track change marks a boundary at the current
    /// write position: the recorder of the ending track reads up to it, the next one starts at it,
    /// so no audio is dropped or recorded twice at the transition.
    /// </summary>
    public sealed class AudioThrottler: IAudioThrottler, IDisposable
    {
        private bool _disposed;
        private readonly object _lockObject;

        private const int BUFFER_TOTAL_SIZE_IN_SECOND = 10;
        private const int MAX_KEPT_BOUNDARIES = 16;
        private const int WAIT_PREVIOUS_RECORDER_TIMEOUT_MS = 3_000;
        private const int WAIT_PACE_MS = 20;

        private readonly IMainAudioSession _audioSession;
        private readonly List<long> _boundaries = new List<long>();

        private CancellationTokenSource _cancellationTokenSource;
        private WasapiLoopbackCapture _waveIn;
        private IAudioCircularBuffer _buffer;
        private long _totalBytesWritten;
        private long _totalBytesRead;

        private int BlockAlign => _waveIn.WaveFormat.BlockAlign;
        private int ReadChunkLength => AlignDown(_waveIn.WaveFormat.AverageBytesPerSecond);
        private int BufferMaxLength => AlignDown(_waveIn.WaveFormat.AverageBytesPerSecond * BUFFER_TOTAL_SIZE_IN_SECOND);

        public bool Running { get; set; }
        public WaveFormat WaveFormat => _waveIn.WaveFormat;

        public bool BufferIsReady
        {
            get
            {
                lock (_lockObject)
                {
                    return _buffer != null && _buffer.Count >= ReadChunkLength;
                }
            }
        }

        public long ReadPosition
        {
            get
            {
                lock (_lockObject)
                {
                    return _totalBytesRead;
                }
            }
        }

        public AudioThrottler(IMainAudioSession audioSession)
        {
            _audioSession = audioSession;
            _lockObject = new object();
        }

        public async Task Run(CancellationTokenSource cancellationTokenSource)
        {
            _cancellationTokenSource = cancellationTokenSource;

            if (_audioSession.AudioMMDevicesManager.AudioEndPointDevice == null) return;

            Running = true;

            _waveIn = new WasapiLoopbackCapture(_audioSession.AudioMMDevicesManager.AudioEndPointDevice);
            _waveIn.ShareMode = AudioClientShareMode.Shared;
            _waveIn.DataAvailable += WaveIn_DataAvailable;

            var silencer = CreateSilencer();
            silencer.Play();

            await Task.Delay(50);
            _waveIn.StartRecording();

            while (Running)
            {
                if (_cancellationTokenSource.IsCancellationRequested) return;
                await Task.Delay(100);
            }

            silencer.Stop();
            silencer.Dispose();

            _waveIn.StopRecording();
        }

        private WaveOutEvent CreateSilencer()
        {
            var silenceProvider = new SilenceProvider(_waveIn.WaveFormat).ToSampleProvider();
            var wo = new WaveOutEvent();
            wo.Init(silenceProvider);
            return wo;
        }

        public long MarkTrackBoundary()
        {
            lock (_lockObject)
            {
                var position = _totalBytesWritten;
                if (!_boundaries.Contains(position)) _boundaries.Add(position);
                // only boundaries close to the read position are still needed
                if (_boundaries.Count > MAX_KEPT_BOUNDARIES) _boundaries.RemoveAt(0);
                return position;
            }
        }

        public long? GetEndPosition(long startPosition)
        {
            lock (_lockObject)
            {
                return EndPositionOf(startPosition);
            }
        }

        public void DiscardUntil(long position)
        {
            lock (_lockObject)
            {
                if (_buffer == null || _totalBytesRead >= position) return;
                var skip = (int) Math.Min(position - _totalBytesRead, _buffer.Count);
                _buffer.Advance(skip);
                _totalBytesRead += skip;
            }
        }

        public async Task WaitForReadPosition(long position)
        {
            var waited = 0;
            while (ReadPosition < position && waited < WAIT_PREVIOUS_RECORDER_TIMEOUT_MS)
            {
                if (_cancellationTokenSource?.IsCancellationRequested == true) return;
                await Task.Delay(WAIT_PACE_MS);
                waited += WAIT_PACE_MS;
            }

            // the previous recorder never drained its part (skipped / failed): drop it
            DiscardUntil(position);
        }

        public AudioWaveBuffer Read(long startPosition, bool drain = false)
        {
            lock (_lockObject)
            {
                if (_buffer == null) return null;
                // the previous recorder has not consumed the end of its track yet
                if (_totalBytesRead < startPosition) return null;

                int count;
                var endPosition = EndPositionOf(startPosition);
                if (endPosition.HasValue)
                {
                    // the track ended: read everything up to the boundary, never past it
                    if (_totalBytesRead >= endPosition.Value) return null;
                    count = (int) Math.Min(_buffer.Count, endPosition.Value - _totalBytesRead);
                }
                else if (drain)
                {
                    count = _buffer.Count;
                }
                else
                {
                    if (_buffer.Count < ReadChunkLength) return null;
                    count = ReadChunkLength;
                }

                count = AlignDown(count);
                if (count <= 0) return null;

                var read = _buffer.Read(out var data, 0, count);
                _totalBytesRead += read;

                return read > 0 ? new AudioWaveBuffer {Buffer = data, BytesRecordedCount = read} : null;
            }
        }

        private long? EndPositionOf(long startPosition)
        {
            long? end = null;
            foreach (var boundary in _boundaries.Where(b => b > startPosition))
            {
                if (end == null || boundary < end) end = boundary;
            }

            return end;
        }

        private void WaveIn_DataAvailable(object sender, WaveInEventArgs e)
        {
            if (!Running) return;

            lock (_lockObject)
            {
                if (_buffer == null)
                {
                    _buffer = new AudioCircularBuffer(BufferMaxLength);
                }

                // never write a partial frame, it would shift every following sample
                var free = AlignDown(_buffer.MaxLength - _buffer.Count);
                var count = Math.Min(AlignDown(e.BytesRecorded), free);
                if (count <= 0) return;

                _totalBytesWritten += _buffer.Write(e.Buffer, 0, count);
            }
        }

        private int AlignDown(int count)
        {
            return count - count % BlockAlign;
        }

        #region Dispose
        public void Dispose()
        {
            Dispose(true);

            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                _cancellationTokenSource?.Cancel();
                _waveIn?.Dispose();
            }

            _disposed = true;
        }

        #endregion Dispose
    }
}
