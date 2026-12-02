using System.IO;
using Telenec.Mail.App.Models;

namespace Telenec.Mail.App.Services.Mail;

public interface IMailSearchService
{
    Task<IReadOnlyList<MailSearchHitData>>
        SearchFolderAsync(
            string folderId,
            string searchText,
            int maximumResultCount = 200,
            CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailSearchHitData>>
        SearchMailboxAsync(
            string searchText,
            int maximumResultCount = 200,
            CancellationToken cancellationToken = default);

    // Automatic classification is restricted to freshly detected INBOX UIDs.
    Task<AutomaticSpamFilterResult> FilterInboxSpamAsync(
        Guid accountId,
        uint expectedUidValidity,
        IReadOnlyCollection<uint> uniqueIds,
        IReadOnlyCollection<string> blockedSenders,
        CancellationToken cancellationToken = default);

    // Read-only, uncapped exact sender lookup within one explicitly chosen folder.
    Task<IReadOnlyList<MailSearchHitData>> FindBySendersAsync(
        Guid accountId,
        string folderId,
        IReadOnlyCollection<string> senderAddresses,
        CancellationToken cancellationToken = default);

    Task<MailMessageData?>
        LoadMessageAsync(
            MailSearchHitData searchHit,
            CancellationToken cancellationToken = default);

    Task DownloadAttachmentAsync(
        MailSearchHitData searchHit,
        string partSpecifier,
        Stream destination,
        CancellationToken cancellationToken = default);

    Task<bool> MarkAsReadAsync(
        MailSearchHitData searchHit,
        CancellationToken cancellationToken = default);

    Task<bool> MarkAsUnreadAsync(
        MailSearchHitData searchHit,
        CancellationToken cancellationToken = default);

    Task<bool> SetKeywordAsync(
        MailSearchHitData searchHit,
        string keyword,
        bool isEnabled,
        CancellationToken cancellationToken = default);

    Task<MailMoveResult> MoveToTrashAsync(
        MailSearchHitData searchHit,
        CancellationToken cancellationToken = default);

    Task CopyAsync(
        MailSearchHitData searchHit,
        string targetFolderId,
        CancellationToken cancellationToken = default);

    // Explicit account binding for spam classification and its later undo.
    Task<MailMoveResult> MoveForSpamClassificationAsync(
        Guid accountId,
        MailSearchHitData searchHit,
        string targetFolderId,
        CancellationToken cancellationToken = default,
        uint? expectedTargetUidValidity = null);

    Task<MailMoveResult> MoveAsync(
        MailSearchHitData searchHit,
        string targetFolderId,
        CancellationToken cancellationToken = default);
}