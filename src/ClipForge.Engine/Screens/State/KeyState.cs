namespace ClipForge.Engine.Screens.State;

/// <summary>SET-6: the open file twitch.json.</summary>
public enum KeyFile { None, NotChecked, Accepted, Rejected, Unreadable }

/// <summary>SET-6: the encrypted copy next to it. A copy that does not open is the same as none.</summary>
public enum KeyCopy { None, Works, NotSaved, Rejected }

/// <summary>SET-6: the folder of the secrets.</summary>
public enum SecretsFolder { There, NotSet, Missing }

/// <summary>The key of Twitch; the rows of the table SET-6 are pairs of the file and the copy.</summary>
/// <param name="Path">The folder of the secrets; null: not set.</param>
/// <param name="NoConnection">Twitch gave no clear answer to the last request; it says nothing about the key.</param>
public sealed record KeyState(KeyFile File, KeyCopy Copy, SecretsFolder Folder, string? Path = null, bool NoConnection = false);
