namespace ClipForge.Engine.Data;

/// <summary>The program refuses to go on; the message is a ready phrase for the user, without personal data.</summary>
public sealed class RefusedException(string message, Exception? inner = null) : Exception(message, inner);
