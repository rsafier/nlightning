using System.Diagnostics.CodeAnalysis;

namespace NLightning.Domain.Exceptions;

/// <summary>
/// A stateful SHRINCS signature was refused because of its one-time state: the key has no unused counter left, the
/// counter store failed to commit a claim, or the store returned a counter it must never return. Nothing was signed.
/// </summary>
[ExcludeFromCodeCoverage]
public class ShrincsStateException : Exception
{
    public ShrincsStateException(string message) : base(message) { }
    public ShrincsStateException(string message, Exception innerException) : base(message, innerException) { }
}