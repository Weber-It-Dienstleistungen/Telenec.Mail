using Telenec.Mail.App.Models;
using Telenec.Mail.App.Services.Storage;

namespace Telenec.Mail.App.Services.Mail;

/// <summary>
/// Explicit sender classification, independent of the UI and automatic mail rules.
/// The caller must suspend synchronization and prevent concurrent mailbox mutations.
/// </summary>
public sealed class SpamClassificationService
{
    private readonly IMailSearchService _search;
    private readonly IMailDataSource _mailDataSource;
    private readonly IMailAccountStore _accounts;
    private readonly SpamSenderStore _senders;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SpamClassificationService(
        IMailSearchService search,
        IMailDataSource mailDataSource,
        IMailAccountStore accounts,
        SpamSenderStore senders)
    {
        _search = search;
        _mailDataSource = mailDataSource;
        _accounts = accounts;
        _senders = senders;
    }

    public async Task<SpamClassificationResult> ClassifyAsync(
        Guid accountId,
        IReadOnlyCollection<MailSearchHitData> selectedHits,
        bool markAsSpam,
        CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("Die Account-ID darf nicht leer sein.", nameof(accountId));
        }

        ArgumentNullException.ThrowIfNull(selectedHits);
        var selected = selectedHits.ToArray();

        if (selected.Length == 0 || selected.Any(hit => hit is null ||
            hit.UniqueId == 0 || hit.UidValidity == 0 ||
            string.IsNullOrWhiteSpace(hit.FolderId)))
        {
            throw new ArgumentException("Die Nachrichtenauswahl ist ungültig.", nameof(selectedHits));
        }

        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in selected)
        {
            if (!SpamSenderStore.TryNormalizeSenderAddress(hit.SenderAddress, out var address))
            {
                throw new InvalidOperationException(
                    "Mindestens eine ausgewählte Nachricht besitzt keine eindeutige Absenderadresse.");
            }

            requested.Add(address);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureActiveAccountAsync(accountId, cancellationToken);

            // Read/validate the persisted list before any server mutations.
            await _senders.GetBlockedSendersAsync(accountId, cancellationToken);

            var folders = await _mailDataSource.GetFoldersAsync(cancellationToken);
            await EnsureActiveAccountAsync(accountId, cancellationToken);

            var spamFolders = folders.Where(folder => folder.IsSpamFolder).ToArray();
            var inboxFolders = folders.Where(folder => string.Equals(
                folder.FolderId, "INBOX", StringComparison.OrdinalIgnoreCase)).ToArray();

            if (spamFolders.Length != 1 || inboxFolders.Length != 1 ||
                string.Equals(spamFolders[0].FolderId, inboxFolders[0].FolderId,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Posteingang oder Spamordner konnte nicht eindeutig ermittelt werden.");
            }

            var spamId = spamFolders[0].FolderId;
            var inboxId = inboxFolders[0].FolderId;
            var massSourceId = markAsSpam ? inboxId : spamId;
            var targetId = markAsSpam ? spamId : inboxId;

            if (selected.Any(hit =>
                string.Equals(hit.FolderId, targetId, StringComparison.OrdinalIgnoreCase) ||
                (!markAsSpam && !string.Equals(hit.FolderId, spamId,
                    StringComparison.OrdinalIgnoreCase)) ||
                !folders.Any(folder => string.Equals(folder.FolderId, hit.FolderId,
                    StringComparison.OrdinalIgnoreCase))))
            {
                throw new InvalidOperationException(
                    "Die ausgewählten Nachrichten passen nicht zur gewünschten Spam-Aktion.");
            }

            var addresses = requested.OrderBy(address => address, StringComparer.Ordinal).ToArray();

            // Build the complete plan before making changes.
            // Other folders contribute only explicitly selected messages.
            var sourceIds = selected.Select(hit => hit.FolderId)
                .Append(massSourceId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var plan = new List<MailSearchHitData>();

            foreach (var sourceId in sourceIds)
            {
                var found = await _search.FindBySendersAsync(
                    accountId, sourceId, addresses, cancellationToken);

                var explicitSelection = selected.Where(hit => string.Equals(
                    hit.FolderId, sourceId, StringComparison.OrdinalIgnoreCase)).ToArray();

                foreach (var hit in explicitSelection)
                {
                    if (!found.Any(candidate => SameIdentity(candidate, hit)))
                    {
                        throw new InvalidOperationException(
                            "Eine ausgewählte Nachricht ist nicht mehr eindeutig verfügbar.");
                    }
                }

                plan.AddRange(string.Equals(sourceId, massSourceId,
                    StringComparison.OrdinalIgnoreCase)
                    ? found
                    : found.Where(candidate => explicitSelection.Any(hit => SameIdentity(candidate, hit))));
            }

            await EnsureActiveAccountAsync(accountId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var confirmed = new List<SpamClassificationMove>();
            var changed = Array.Empty<string>();
            var mutationAttempted = false;
            var listWriteAttempted = false;

            try
            {
                foreach (var hit in plan)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await EnsureActiveAccountAsync(accountId, cancellationToken);
                    mutationAttempted = true;

                    var moved = await _search.MoveForSpamClassificationAsync(
                        accountId, hit, targetId, cancellationToken);

                    if (moved.TargetUidValidity == 0 || moved.UidMappings.Count != 1 ||
                        moved.UidMappings[0].SourceUniqueId != hit.UniqueId ||
                        moved.UidMappings[0].TargetUniqueId == 0 ||
                        !string.Equals(moved.SourceFolderId, hit.FolderId, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(moved.TargetFolderId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "Der Mailserver hat eine Verschiebung nicht eindeutig bestätigt.");
                    }

                    confirmed.Add(new SpamClassificationMove(hit, hit with
                    {
                        FolderId = moved.TargetFolderId,
                        UidValidity = moved.TargetUidValidity,
                        UniqueId = moved.UidMappings[0].TargetUniqueId
                    }));
                }

                // Persist only after the whole server plan was confirmed.
                await EnsureActiveAccountAsync(accountId, cancellationToken);
                listWriteAttempted = true;
                changed = (await _senders.SetBlockedAsync(
                    accountId, addresses, markAsSpam, cancellationToken)).ToArray();

                return new SpamClassificationResult(
                    accountId, markAsSpam, confirmed.ToArray(), changed, true, false, false);
            }
            catch when (mutationAttempted || listWriteAttempted)
            {
                // A failed MOVE can still have changed server state.
                // Never retry or roll back an unconfirmed UID mapping automatically.
                return new SpamClassificationResult(
                    accountId, markAsSpam, confirmed.ToArray(), changed, false,
                    confirmed.Count != plan.Count, listWriteAttempted);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureActiveAccountAsync(
        Guid accountId, CancellationToken cancellationToken)
    {
        if (MailboxConnectivityState.IsOfflineCacheActive ||
            (await _accounts.GetActiveAccountAsync(cancellationToken))?.AccountId != accountId)
        {
            throw new InvalidOperationException(
                "Das gewählte Mailkonto ist nicht aktiv oder befindet sich im Offlinebetrieb.");
        }
    }

    private static bool SameIdentity(MailSearchHitData candidate, MailSearchHitData expected)
    {
        return candidate.UniqueId == expected.UniqueId &&
            candidate.UidValidity == expected.UidValidity &&
            string.Equals(candidate.FolderId, expected.FolderId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.MessageId?.Trim(), expected.MessageId?.Trim(), StringComparison.Ordinal) &&
            SpamSenderStore.TryNormalizeSenderAddress(candidate.SenderAddress, out var candidateSender) &&
            SpamSenderStore.TryNormalizeSenderAddress(expected.SenderAddress, out var expectedSender) &&
            string.Equals(candidateSender, expectedSender, StringComparison.Ordinal);
    }
}

public sealed record SpamClassificationMove(
    MailSearchHitData Original,
    MailSearchHitData Moved);

public sealed record SpamClassificationResult(
    Guid AccountId,
    bool MarkAsSpam,
    IReadOnlyList<SpamClassificationMove> ConfirmedMoves,
    IReadOnlyList<string> ChangedBlockedSenders,
    bool Completed,
    bool ServerStateUncertain,
    bool BlockListStateUncertain);
