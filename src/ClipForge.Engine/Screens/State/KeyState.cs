namespace ClipForge.Engine.Screens.State;

/// <summary>SET-6: the open file twitch.json.</summary>
public enum KeyFile { None, NotChecked, Accepted, Rejected, Unreadable }

/// <summary>SET-6: the encrypted copy next to it. A copy that does not open is the same as none.</summary>
public enum KeyCopy { None, Works, NotSaved, Rejected }

/// <summary>SET-6: the folder of the secrets.</summary>
public enum SecretsFolder { There, NotSet, Missing }

/// <summary>OVR-1: how the last check went. NoConnection: Twitch did not answer at all; Failed: it did, or the failure is our own.</summary>
public enum CheckResult { Good, NoConnection, Failed }

/// <summary>The key of Twitch; the rows of the table SET-6 are pairs of the file and the copy.</summary>
/// <param name="Path">The folder of the secrets; null: not set.</param>
/// <param name="Check">Of the last request; a failure says nothing about the key.</param>
public sealed record KeyState(KeyFile File, KeyCopy Copy, SecretsFolder Folder, string? Path = null, CheckResult Check = CheckResult.Good);
