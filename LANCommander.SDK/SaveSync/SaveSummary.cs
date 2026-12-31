using System;

namespace LANCommander.SDK.SaveSync;

/// <summary>What a set of save files looks like, either on disk or inside a server save.</summary>
/// <param name="Fingerprint">Hash of entry names and contents. Timestamps don't affect it.</param>
/// <param name="LastModified">Newest file time, which tracks play better than upload time.</param>
public record SaveSummary(string Fingerprint, int FileCount, long Size, DateTime? LastModified)
{
    public bool IsEmpty => FileCount == 0;
}

public record SaveConflict(
    Guid GameId,
    string GameTitle,
    SaveSummary Local,
    SaveSummary Server,
    DateTime ServerUploadedOn);

public enum CloudSaveState
{
    /// <summary>The game has no save paths.</summary>
    Unavailable,
    NoSaves,
    UpToDate,
    NotUploaded,
    NewerInCloud,
    Conflict,
    /// <summary>The local files belong to a different profile.</summary>
    OtherProfile,
}

/// <param name="Server">Null when there's no server save, or it didn't need downloading to tell the state.</param>
public record CloudSaveStatus(
    CloudSaveState State,
    Guid GameId,
    string GameTitle = null,
    SaveSummary Local = null,
    SaveSummary Server = null,
    DateTime? ServerUploadedOn = null);

public enum SaveConflictChoice
{
    KeepLocal,
    KeepServer,
    Cancel,
}

public interface ISaveConflictResolver
{
    /// <summary>False when the player has turned the prompt off.</summary>
    bool IsEnabled { get; }

    System.Threading.Tasks.Task<SaveConflictChoice> ResolveAsync(SaveConflict conflict);
}
