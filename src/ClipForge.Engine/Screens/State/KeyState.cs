namespace ClipForge.Engine.Screens.State;

/// <summary>SET-6: the open file twitch.json.</summary>
public enum KeyFile { None, NotChecked, Accepted, Rejected, Unreadable }

/// <summary>SET-6: the encrypted copy next to it. A copy that does not open is the same as none.</summary>
public enum KeyCopy { None, Works, NotSaved, Rejected }

/// <summary>SET-6: the folder of the secrets.</summary>
public enum SecretsFolder { There, NotSet, Missing }

/// <summary>The key of Twitch; the rows of the table SET-6 are pairs of the file and the copy. Task 3.6 fills it.</summary>
public sealed record KeyState(KeyFile File, KeyCopy Copy, SecretsFolder Folder);
