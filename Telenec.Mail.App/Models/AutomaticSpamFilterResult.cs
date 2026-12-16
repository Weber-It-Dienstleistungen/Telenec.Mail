namespace Telenec.Mail.App.Models;

/// <summary>
/// Distinguishes recognized blocked senders from confirmed server moves.
/// Even an unconfirmed spam move must not be handed to ordinary rules or
/// used for a desktop notification during this incoming batch.
/// </summary>
public sealed record AutomaticSpamFilterResult(
    IReadOnlyList<uint> RecognizedUniqueIds,
    IReadOnlyList<uint> MovedUniqueIds)
{
    // Restored messages are not new arrivals and must bypass rules and notifications.
    public IReadOnlyList<uint> RestoredUniqueIds { get; init; } = Array.Empty<uint>();

    public static AutomaticSpamFilterResult Empty { get; } =
        new(Array.Empty<uint>(), Array.Empty<uint>());
}
