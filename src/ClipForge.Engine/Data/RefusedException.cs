namespace ClipForge.Engine.Data;

/// <summary>The program refuses to go on; the message is a ready phrase for the user, without personal data.</summary>
public class RefusedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>STEP-3: something is wrong with settings.json or with what it leads to; a repeat would not help, only the user.</summary>
public sealed class SettingsException(string message, Exception? inner = null) : RefusedException(message, inner);
