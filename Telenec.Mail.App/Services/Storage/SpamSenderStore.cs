using System.IO;
using System.Text.Json;
using MimeKit;

namespace Telenec.Mail.App.Services.Storage;

/// <summary>
/// Local explicit sender block list. Independent of user-defined mail rules.
/// Registered as a singleton so read/modify/write operations are serialized.
/// </summary>
public sealed class SpamSenderStore
{
    private const int CurrentDocumentVersion = 1;
    private readonly ISettingsStore _settingsStore;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SpamSenderStore(ISettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
    }

    // Compare complete mailbox addresses only; never match domains or substrings.
    // Display names and address lists are not valid inputs.
    public static bool TryNormalizeSenderAddress(string? address, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var trimmed = address.Trim();

        if (trimmed.Length > 500 ||
            trimmed.Any(char.IsControl) ||
            !MailboxAddress.TryParse(trimmed, out var mailbox) ||
            mailbox is null ||
            !string.Equals(trimmed, mailbox.Address, StringComparison.Ordinal) ||
            !mailbox.Address.Contains('@'))
        {
            return false;
        }

        normalized = mailbox.Address.ToLowerInvariant();
        return true;
    }

    public async Task<IReadOnlyList<string>> GetBlockedSendersAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        ValidateAccountId(accountId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var addresses = await ReadCoreAsync(accountId, cancellationToken);
            return addresses.OrderBy(address => address, StringComparer.Ordinal).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Atomically apply a batch to the local document. Returns only addresses
    /// whose membership actually changed, for precise undo bookkeeping.
    /// Invalid inputs or corrupt/unknown documents must not overwrite stored data.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetBlockedAsync(
        Guid accountId,
        IEnumerable<string> senderAddresses,
        bool blocked,
        CancellationToken cancellationToken = default)
    {
        ValidateAccountId(accountId);
        ArgumentNullException.ThrowIfNull(senderAddresses);

        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in senderAddresses)
        {
            if (!TryNormalizeSenderAddress(address, out var normalized))
            {
                throw new ArgumentException(
                    "Mindestens eine Absenderadresse ist ungültig.",
                    nameof(senderAddresses));
            }

            requested.Add(normalized);
        }

        if (requested.Count == 0)
        {
            return Array.Empty<string>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = await ReadCoreAsync(accountId, cancellationToken);
            var changed = new List<string>();

            foreach (var address in requested.OrderBy(value => value, StringComparer.Ordinal))
            {
                if (blocked ? current.Add(address) : current.Remove(address))
                {
                    changed.Add(address);
                }
            }

            if (changed.Count != 0)
            {
                var document = new BlockedSendersDocument(
                    CurrentDocumentVersion,
                    current.OrderBy(address => address, StringComparer.Ordinal).ToArray());

                await _settingsStore.SetAccountSettingAsync(
                    accountId,
                    SettingsKeys.SpamBlockedSenders,
                    JsonSerializer.Serialize(document),
                    cancellationToken);
            }

            return changed.ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HashSet<string>> ReadCoreAsync(
        Guid accountId, CancellationToken cancellationToken)
    {
        var json = await _settingsStore.GetAccountSettingAsync(
            accountId, SettingsKeys.SpamBlockedSenders, cancellationToken);

        var addresses = new HashSet<string>(StringComparer.Ordinal);

        // Only a genuinely missing setting represents a new, empty list.
        if (json is null)
        {
            return addresses;
        }

        BlockedSendersDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<BlockedSendersDocument>(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "Die lokale Absender-Sperrliste ist beschädigt.", exception);
        }

        if (document is null ||
            document.Version != CurrentDocumentVersion ||
            document.Addresses is null)
        {
            throw new InvalidDataException(
                "Die lokale Absender-Sperrliste besitzt ein unbekanntes Format.");
        }

        foreach (var address in document.Addresses)
        {
            if (!TryNormalizeSenderAddress(address, out var normalized) ||
                !string.Equals(normalized, address, StringComparison.Ordinal) ||
                !addresses.Add(normalized))
            {
                throw new InvalidDataException(
                    "Die lokale Absender-Sperrliste enthält ungültige Einträge.");
            }
        }

        return addresses;
    }

    private static void ValidateAccountId(Guid accountId)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("Die Account-ID darf nicht leer sein.", nameof(accountId));
        }
    }

    private sealed record BlockedSendersDocument(int Version, string[] Addresses);
}
