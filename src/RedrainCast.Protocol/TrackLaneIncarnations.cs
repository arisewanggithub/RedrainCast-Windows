namespace RedrainCast.Protocol;

public enum MediaLaneTrack { Video = 1, Audio = 2 }

/// <summary>
/// Incarnation state for one authenticated session/media-token owner. Create a new instance
/// for a new owner; source generation is separate and must not reset this state.
/// </summary>
public sealed class TrackLaneIncarnations
{
    private readonly object gate = new();
    private int video;
    private int audio;

    public int Current(MediaLaneTrack track)
    {
        ValidateTrack(track);
        lock (gate) return track == MediaLaneTrack.Video ? video : audio;
    }

    /// <summary>Allocates the next local incarnation, failing without mutation at int32 maximum.</summary>
    public int Next(MediaLaneTrack track)
    {
        ValidateTrack(track);
        lock (gate)
        {
            ref var current = ref (track == MediaLaneTrack.Video ? ref video : ref audio);
            var next = checked(current + 1);
            current = next;
            return next;
        }
    }

    /// <summary>Atomically admits a remote incarnation only when it supersedes the current one.</summary>
    public bool TryAccept(MediaLaneTrack track, int incarnation)
    {
        ValidateTrack(track);
        if (incarnation <= 0) throw new ArgumentOutOfRangeException(nameof(incarnation));
        lock (gate)
        {
            ref var current = ref (track == MediaLaneTrack.Video ? ref video : ref audio);
            if (incarnation <= current) return false;
            current = incarnation;
            return true;
        }
    }

    private static void ValidateTrack(MediaLaneTrack track)
    {
        if (track is not (MediaLaneTrack.Video or MediaLaneTrack.Audio))
            throw new ArgumentOutOfRangeException(nameof(track));
    }
}
