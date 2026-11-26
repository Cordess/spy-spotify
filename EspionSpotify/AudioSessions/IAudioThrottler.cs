using System.Threading;
using System.Threading.Tasks;
using EspionSpotify.Models;
using NAudio.Wave;

namespace EspionSpotify.AudioSessions
{
    public interface IAudioThrottler
    {
        bool Running { get; set; }
        WaveFormat WaveFormat { get; }
        bool BufferIsReady { get; }
        long ReadPosition { get; }

        Task Run(CancellationTokenSource cancellationTokenSource);

        /// <summary>Marks a track change at the current write position and returns it.</summary>
        long MarkTrackBoundary();

        /// <summary>First boundary after <paramref name="startPosition"/>, i.e. where that recording ends.</summary>
        long? GetEndPosition(long startPosition);

        /// <summary>Drops unread audio before <paramref name="position"/>.</summary>
        void DiscardUntil(long position);

        /// <summary>Waits until earlier recorders have read everything before <paramref name="position"/>.</summary>
        Task WaitForReadPosition(long position);

        /// <summary>Reads audio belonging to the recording that started at <paramref name="startPosition"/>.</summary>
        AudioWaveBuffer Read(long startPosition, bool drain = false);

        void Dispose();
    }
}
