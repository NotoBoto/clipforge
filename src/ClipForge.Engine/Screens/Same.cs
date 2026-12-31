namespace ClipForge.Engine.Screens;

/// <summary>A list equal to another one with the same items, so the records that hold it are compared by what they show.</summary>
public sealed class Same<T>(IEnumerable<T> items) : List<T>(items), IEquatable<Same<T>>
{
    public bool Equals(Same<T>? other) => other is not null && this.SequenceEqual(other);

    public override bool Equals(object? obj) => Equals(obj as Same<T>);

    public override int GetHashCode() => Count;
}
