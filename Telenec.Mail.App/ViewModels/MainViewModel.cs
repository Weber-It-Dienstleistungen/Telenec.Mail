using MailKit.Security;
using Microsoft.Extensions.Logging;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Telenec.Mail.App.Models;
using Telenec.Mail.App.Services.Mail;

namespace Telenec.Mail.App.ViewModels;

public sealed class MainViewModel : BaseViewModel
{
    private const int MessagePageSize =
        20;

    private readonly IMailDataSource _mailDataSource;

    private readonly IMailMessageStateSource
        _mailMessageStateSource;

    private readonly IMailPermanentDeleteService
        _mailPermanentDeleteService;

    private readonly ILogger<MainViewModel>
        _logger;

    private readonly Dictionary<string, uint>
        _uidValidityByFolder =
            new(
                StringComparer.OrdinalIgnoreCase);

    private int _mailMoveOperationState;
    private int _mailSynchronizationOperationState;
    private int _messagePageLoadOperationState;

    private int _loadedMessageLimit =
        MessagePageSize;

    private MailFolderItemViewModel? _selectedFolder;
    private MailMessageItemViewModel? _selectedMessage;

    private MailMoveResult? _lastMoveOperation;
    internal SpamClassificationResult? LastSpamClassification { get; private set; }

    internal void RememberSpamClassification(SpamClassificationResult? operation)
    {
        SetLastMoveOperation(null);
        LastSpamClassification = operation;
    }

    internal bool TryGetSpamSelectionHits(
        MailFolderItemViewModel source,
        IReadOnlyList<MailMessageItemViewModel> messages,
        out MailSearchHitData[] hits)
    {
        hits = Array.Empty<MailSearchHitData>();
        if (!ReferenceEquals(SelectedFolder, source) || IsLoading || IsLoadingMoreMessages ||
            messages.Count == 0 ||
            !_uidValidityByFolder.TryGetValue(source.FolderId, out var validity) || validity == 0 ||
            messages.Any(message => message.UniqueId == 0 || !Messages.Contains(message)))
        {
            return false;
        }

        hits = messages.Select(message => new MailSearchHitData(
            source.FolderId, validity, message.UniqueId, message.MessageId,
            message.Sender, message.SenderAddress, message.RecipientAddress,
            message.Subject, DateTimeOffset.MinValue, message.IsUnread)).ToArray();
        return true;
    }

    private CancellationTokenSource?
        _folderLoadCancellationSource;

    private bool _isInitialized;
    private bool _isLoading;
    private bool _hasLoadError;
    private bool _isEmptyFolder;
    private bool _hasMoreMessages;

    private bool _suppressAutomaticReadMarking;

    private readonly SemaphoreSlim _readStateGate = new(1, 1);
    private bool _isExplicitReadStateChangeRunning;

    private string _loadingMessage =
        "Postfach wird geladen …";

    private string _loadErrorMessage =
        string.Empty;

    private string _connectionStatusText =
        "Verbindung wird hergestellt …";

    private MailConnectionState _connectionState =
        MailConnectionState.Connecting;

    public MainViewModel(
        IMailDataSource mailDataSource,
        IMailMessageStateSource mailMessageStateSource,
        IMailPermanentDeleteService mailPermanentDeleteService,
        ILogger<MainViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(
            mailDataSource);

        ArgumentNullException.ThrowIfNull(
            mailMessageStateSource);

        ArgumentNullException.ThrowIfNull(
            mailPermanentDeleteService);

        ArgumentNullException.ThrowIfNull(
            logger);

        _mailDataSource =
            mailDataSource;

        _mailMessageStateSource =
            mailMessageStateSource;

        _mailPermanentDeleteService =
            mailPermanentDeleteService;

        _logger =
            logger;

        MailFolders =
            new ObservableCollection<
                MailFolderItemViewModel>();

        Messages =
            new ObservableCollection<
                MailMessageItemViewModel>();
    }

    public string ApplicationTitle =>
        "Telenec Mail";

    public ObservableCollection<
        MailFolderItemViewModel> MailFolders
    { get; }

    public ObservableCollection<
        MailMessageItemViewModel> Messages
    { get; }

    public bool CanUndoLastMove =>
        _lastMoveOperation?.CanUndo == true &&
        !IsLoading &&
        !IsLoadingMoreMessages &&
        !IsMailMoveOperationRunning;

    public bool IsTrashFolderSelected =>
        _selectedFolder is not null &&
        string.Equals(
            _selectedFolder.DisplayName,
            "Papierkorb",
            StringComparison.OrdinalIgnoreCase);

    public string MessageActionToolTip =>
        IsTrashFolderSelected
            ? "Nachricht wiederherstellen"
            : "Nachricht löschen";

    public string MessageActionGlyph =>
        IsTrashFolderSelected
            ? "\uE72B"
            : "\uE74D";

    public bool HasMoreMessages
    {
        get =>
            _hasMoreMessages;

        private set
        {
            if (_hasMoreMessages ==
                value)
            {
                return;
            }

            _hasMoreMessages =
                value;

            OnPropertyChanged();

            OnPropertyChanged(
                nameof(CanLoadMoreMessages));
        }
    }

    public bool IsLoadingMoreMessages =>
        Volatile.Read(
            ref _messagePageLoadOperationState) != 0;

    public bool CanLoadMoreMessages =>
        HasMoreMessages &&
        !IsLoading &&
        !IsLoadingMoreMessages &&
        !IsMailSynchronizationRunning &&
        !IsMailMoveOperationRunning;

    private bool IsMailMoveOperationRunning =>
        Volatile.Read(
            ref _mailMoveOperationState) != 0;

    private bool IsMailSynchronizationRunning =>
        Volatile.Read(
            ref _mailSynchronizationOperationState) != 0;

    public MailFolderItemViewModel? SelectedFolder
    {
        get =>
            _selectedFolder;

        set
        {
            if (ReferenceEquals(
                    _selectedFolder,
                    value))
            {
                return;
            }

            _selectedFolder =
                value;

            ResetMessagePagingState();

            OnPropertyChanged();

            NotifySelectedFolderActionStateChanged();

            if (_isInitialized &&
                value is not null)
            {
                _ =
                    LoadFolderMessagesAsync(
                        value);
            }
        }
    }

    public MailMessageItemViewModel? SelectedMessage
    {
        get =>
            _selectedMessage;

        set
        {
            if (ReferenceEquals(
                    _selectedMessage,
                    value))
            {
                return;
            }

            _selectedMessage =
                value;

            OnPropertyChanged();

            var selectedFolder =
                _selectedFolder;

            if (_isInitialized &&
                !_suppressAutomaticReadMarking &&
                selectedFolder is not null &&
                value is not null &&
                value.IsUnread)
            {
                _ =
                    MarkMessageAsReadAsync(
                        selectedFolder,
                        value);
            }
        }
    }

    public bool IsLoading
    {
        get =>
            _isLoading;

        private set
        {
            if (_isLoading ==
                value)
            {
                return;
            }

            _isLoading =
                value;

            OnPropertyChanged();

            OnPropertyChanged(
                nameof(CanUndoLastMove));

            OnPropertyChanged(
                nameof(CanLoadMoreMessages));
        }
    }

    public string LoadingMessage
    {
        get =>
            _loadingMessage;

        private set
        {
            if (_loadingMessage ==
                value)
            {
                return;
            }

            _loadingMessage =
                value;

            OnPropertyChanged();
        }
    }

    public bool HasLoadError
    {
        get =>
            _hasLoadError;

        private set
        {
            if (_hasLoadError ==
                value)
            {
                return;
            }

            _hasLoadError =
                value;

            OnPropertyChanged();
        }
    }

    public string LoadErrorMessage
    {
        get =>
            _loadErrorMessage;

        private set
        {
            if (_loadErrorMessage ==
                value)
            {
                return;
            }

            _loadErrorMessage =
                value;

            OnPropertyChanged();
        }
    }

    public bool IsEmptyFolder
    {
        get =>
            _isEmptyFolder;

        private set
        {
            if (_isEmptyFolder ==
                value)
            {
                return;
            }

            _isEmptyFolder =
                value;

            OnPropertyChanged();
        }
    }

    public MailConnectionState ConnectionState
    {
        get =>
            _connectionState;

        private set
        {
            if (_connectionState ==
                value)
            {
                return;
            }

            _connectionState =
                value;

            OnPropertyChanged();
        }
    }

    public string ConnectionStatusText
    {
        get =>
            _connectionStatusText;

        private set
        {
            if (_connectionStatusText ==
                value)
            {
                return;
            }

            _connectionStatusText =
                value;

            OnPropertyChanged();
        }
    }

    public async Task InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        if (_isInitialized)
        {
            return;
        }

        await InitializeCoreAsync(
            preferredFolderId: null,
            preferredMessageUniqueId: null,
            preferredMessageId: null,
            cancellationToken);
    }

    public async Task ReloadAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_isInitialized)
        {
            var preferredFolderId =
                SelectedFolder?.FolderId;

            var preferredMessageUniqueId =
                SelectedMessage?.UniqueId;

            var preferredMessageId =
                SelectedMessage?.MessageId;

            CancelCurrentFolderLoad();

            await InitializeCoreAsync(
                preferredFolderId,
                preferredMessageUniqueId,
                preferredMessageId,
                cancellationToken);

            return;
        }

        await SynchronizeCoreAsync(
            showUserFeedback: true,
            cancellationToken);
    }

    public async Task ReinitializeForAccountSwitchAsync(
        CancellationToken cancellationToken = default)
    {
        /*
         * Beim Kontowechsel darf keinerlei operative Aktion
         * des alten Postfachs mehr laufen.
         *
         * Ein Wechsel während eines Mail-Moves, einer
         * Synchronisierung oder eines Paging-Vorgangs könnte
         * sonst nicht mehr eindeutig einem Konto zugeordnet
         * werden.
         */
        if (IsLoading ||
            IsLoadingMoreMessages ||
            IsMailSynchronizationRunning ||
            IsMailMoveOperationRunning)
        {
            throw new InvalidOperationException(
                "Das Postfach ist momentan beschäftigt und kann nicht gewechselt werden.");
        }

        CancelCurrentFolderLoad();

        /*
         * Ein Undo-Snapshot gehört ausschließlich zu dem
         * Konto, in dem die ursprüngliche Verschiebeoperation
         * stattgefunden hat.
         *
         * Er darf unter keinen Umständen auf ein anderes
         * Postfach übertragen werden.
         */
        SetLastMoveOperation(
            null);

        /*
         * InitializeCoreAsync räumt anschließend bewusst
         * Folder-, Nachrichten-, UIDVALIDITY- und Paging-
         * Zustand vollständig auf.
         *
         * Durch _isInitialized = false verhält sich der
         * Vorgang semantisch wie eine komplette frische
         * Postfachinitialisierung, ohne dass dafür ein neues
         * Window oder ein neues MainViewModel benötigt wird.
         */
        _isInitialized =
            false;

        await InitializeCoreAsync(
            preferredFolderId: null,
            preferredMessageUniqueId: null,
            preferredMessageId: null,
            cancellationToken);
    }

    public Task SynchronizeAsync(
        CancellationToken cancellationToken = default)
    {
        return SynchronizeCoreAsync(
            showUserFeedback: false,
            cancellationToken);
    }

    public async Task<bool> LoadMoreMessagesAsync(
        CancellationToken cancellationToken = default)
    {
        var folder =
            _selectedFolder;

        if (folder is null ||
            IsLoading ||
            !HasMoreMessages ||
            Messages.Count == 0 ||
            IsMailSynchronizationRunning ||
            IsMailMoveOperationRunning ||
            !TryBeginMessagePageLoad())
        {
            return false;
        }

        var synchronizeAfterOperation =
            false;

        var pageLoaded =
            false;

        try
        {
            if (!_uidValidityByFolder.TryGetValue(
                    folder.FolderId,
                    out var expectedUidValidity) ||
                expectedUidValidity == 0)
            {
                synchronizeAfterOperation =
                    true;

                return false;
            }

            var currentlyLoadedCount =
                Messages.Count;

            var stateBeforePage =
                await _mailMessageStateSource
                    .GetMessageStatesAsync(
                        folder.FolderId,
                        maximumMessageCount:
                            currentlyLoadedCount,
                        cancellationToken:
                            cancellationToken);

            cancellationToken
                .ThrowIfCancellationRequested();

            if (!ReferenceEquals(
                    _selectedFolder,
                    folder))
            {
                return false;
            }

            ValidateStateSnapshot(
                folder,
                stateBeforePage);

            if (stateBeforePage.UidValidity !=
                    expectedUidValidity ||
                !DoesStateSnapshotMatchLoadedPrefix(
                    stateBeforePage))
            {
                synchronizeAfterOperation =
                    true;

                return false;
            }

            var page =
                await _mailDataSource
                    .GetMessagePageAsync(
                        folder.FolderId,
                        skipMessageCount:
                            currentlyLoadedCount,
                        maximumMessageCount:
                            MessagePageSize,
                        cancellationToken:
                            cancellationToken);

            cancellationToken
                .ThrowIfCancellationRequested();

            if (!ReferenceEquals(
                    _selectedFolder,
                    folder))
            {
                return false;
            }

            var stateAfterPage =
                await _mailMessageStateSource
                    .GetMessageStatesAsync(
                        folder.FolderId,
                        maximumMessageCount:
                            currentlyLoadedCount,
                        cancellationToken:
                            cancellationToken);

            cancellationToken
                .ThrowIfCancellationRequested();

            if (!ReferenceEquals(
                    _selectedFolder,
                    folder))
            {
                return false;
            }

            ValidateStateSnapshot(
                folder,
                stateAfterPage);

            if (stateAfterPage.UidValidity !=
                    expectedUidValidity ||
                !DoesStateSnapshotMatchLoadedPrefix(
                    stateAfterPage))
            {
                synchronizeAfterOperation =
                    true;

                return false;
            }

            var existingUniqueIds =
                Messages
                    .Select(
                        message =>
                            message.UniqueId)
                    .ToHashSet();

            if (page.Any(
                    message =>
                        existingUniqueIds.Contains(
                            message.UniqueId)))
            {
                synchronizeAfterOperation =
                    true;

                return false;
            }

            foreach (var message in page)
            {
                if (message.UniqueId == 0 ||
                    existingUniqueIds.Contains(
                        message.UniqueId))
                {
                    continue;
                }

                Messages.Add(
                    CreateMessageViewModel(
                        message));

                existingUniqueIds.Add(
                    message.UniqueId);
            }

            _loadedMessageLimit =
                checked(
                    _loadedMessageLimit +
                    MessagePageSize);

            IsEmptyFolder =
                Messages.Count == 0;

            if (page.Count <
                MessagePageSize)
            {
                HasMoreMessages =
                    false;
            }
            else
            {
                UpdateHasMoreMessages();
            }

            SetSuccessfulLoadConnectionState();

            pageLoaded =
                page.Count > 0;

            return pageLoaded;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OverflowException)
        {
            HasMoreMessages =
                false;

            return false;
        }
        catch (Exception ex)
        {
            SetSynchronizationErrorState(
                ex);

            return false;
        }
        finally
        {
            EndMessagePageLoad();

            if (synchronizeAfterOperation &&
                ReferenceEquals(
                    _selectedFolder,
                    folder) &&
                !cancellationToken.IsCancellationRequested)
            {
                await SynchronizeCoreAsync(
                    showUserFeedback: false,
                    cancellationToken);
            }
        }
    }

    private async Task SynchronizeCoreAsync(
        bool showUserFeedback,
        CancellationToken cancellationToken)
    {
        if (IsLoading ||
            IsLoadingMoreMessages ||
            !TryBeginSynchronization())
        {
            return;
        }

        var isConnectionRecovery =
            ConnectionState ==
            MailConnectionState.Offline;

        _logger.LogInformation(
            "Mailbox synchronization started. UserInitiated={UserInitiated}, VisibleMessages={VisibleMessageCount}.",
            showUserFeedback,
            Messages.Count);

        if (showUserFeedback)
        {
            HasLoadError =
                false;

            LoadErrorMessage =
                string.Empty;

            ConnectionState =
                MailConnectionState.Connecting;

            ConnectionStatusText =
                isConnectionRecovery
                    ? "Verbindung wird wiederhergestellt …"
                    : "Synchronisieren …";
        }

        try
        {
            var serverFolders =
                await _mailDataSource
                    .GetFoldersAsync(
                        cancellationToken);

            _logger.LogInformation(
                "Mailbox synchronization retrieved {FolderCount} folders.",
                serverFolders.Count);

            cancellationToken
                .ThrowIfCancellationRequested();

            SynchronizeFolderCollection(
                serverFolders);

            if (IsLoading)
            {
                return;
            }

            var folderToSynchronize =
                _selectedFolder;

            if (folderToSynchronize is null)
            {
                SetSelectedMessageWithoutReadMarking(
                    null);

                Messages.Clear();

                HasMoreMessages =
                    false;

                IsEmptyFolder =
                    true;

                SetSuccessfulLoadConnectionState();

                return;
            }

            var synchronizationMessageLimit =
                Math.Max(
                    _loadedMessageLimit,
                    MessagePageSize);

            var stateSnapshot =
                await _mailMessageStateSource
                    .GetMessageStatesAsync(
                        folderToSynchronize.FolderId,
                        maximumMessageCount:
                            synchronizationMessageLimit,
                        cancellationToken:
                            cancellationToken);

            cancellationToken
                .ThrowIfCancellationRequested();

            if (!ReferenceEquals(
                    _selectedFolder,
                    folderToSynchronize))
            {
                return;
            }

            ValidateStateSnapshot(
                folderToSynchronize,
                stateSnapshot);

            var uidValidityChanged =
                HasUidValidityChanged(
                    folderToSynchronize.FolderId,
                    stateSnapshot.UidValidity);

            if (uidValidityChanged)
            {
                SetSelectedMessageWithoutReadMarking(
                    null);

                Messages.Clear();

                _loadedMessageLimit =
                    MessagePageSize;

                HasMoreMessages =
                    false;

                InvalidateLastMoveForFolderIdentityChange(
                    folderToSynchronize.FolderId);
            }

            var requiresFullMessageReload =
                uidValidityChanged ||
                RequiresFullMessageReload(
                    folderToSynchronize.FolderId,
                    stateSnapshot);

            _logger.LogInformation(
                "Mailbox synchronization evaluated server state. FullReload={FullReload}, UidValidityChanged={UidValidityChanged}.",
                requiresFullMessageReload,
                uidValidityChanged);

            if (requiresFullMessageReload)
            {
                var serverMessages =
                    await _mailDataSource
                        .GetMessagesAsync(
                            folderToSynchronize.FolderId,
                            maximumMessageCount:
                                _loadedMessageLimit,
                            cancellationToken:
                                cancellationToken);

                cancellationToken
                    .ThrowIfCancellationRequested();

                if (!ReferenceEquals(
                        _selectedFolder,
                        folderToSynchronize))
                {
                    return;
                }

                SynchronizeMessageCollection(
                    serverMessages);
            }
            else
            {
                SynchronizeMessageReadStates(
                    stateSnapshot.Messages);
            }

            _uidValidityByFolder[
                folderToSynchronize.FolderId] =
                    stateSnapshot.UidValidity;

            IsEmptyFolder =
                Messages.Count == 0;

            UpdateHasMoreMessages();

            SetSuccessfulLoadConnectionState();

            _logger.LogInformation(
                "Mailbox synchronization completed successfully. VisibleMessages={VisibleMessageCount}.",
                Messages.Count);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Mailbox synchronization was cancelled.");
        }
        catch (Exception ex)
        {
            LogMailOperationFailure(
                "Mailbox synchronization",
                ex);

            SetSynchronizationErrorState(
                ex);
        }
        finally
        {
            EndSynchronization();

            _logger.LogInformation(
                "Mailbox synchronization ended. ConnectionState={ConnectionState}.",
                ConnectionState);
        }
    }

    public async Task<bool> DownloadAttachmentAsync(
        MailMessageItemViewModel message,
        MailAttachmentData attachment,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            message);

        ArgumentNullException.ThrowIfNull(
            attachment);

        ArgumentNullException.ThrowIfNull(
            destination);

        var folder =
            _selectedFolder;

        if (folder is null ||
            message.UniqueId == 0 ||
            string.IsNullOrWhiteSpace(
                attachment.PartSpecifier) ||
            !Messages.Contains(
                message))
        {
            return false;
        }

        var attachmentBelongsToMessage =
            message
                .Attachments
                .Any(
                    currentAttachment =>
                        ReferenceEquals(
                            currentAttachment,
                            attachment));

        if (!attachmentBelongsToMessage)
        {
            return false;
        }

        await _mailDataSource
            .DownloadAttachmentAsync(
                folder.FolderId,
                message.UniqueId,
                attachment.PartSpecifier,
                destination,
                cancellationToken);

        return true;
    }

    public async Task<bool> SetMessagesUnreadStateAsync(
        IReadOnlyList<MailMessageItemViewModel> messages,
        bool desiredUnread,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var folder = _selectedFolder;

        if (folder is null ||
            IsLoading ||
            IsLoadingMoreMessages ||
            IsMailMoveOperationRunning ||
            IsMailSynchronizationRunning ||
            _isExplicitReadStateChangeRunning ||
            messages.Count == 0)
        {
            return false;
        }

        var selection = messages.Distinct().ToArray();

        if (selection.Any(message =>
                message.UniqueId == 0 || !Messages.Contains(message)))
        {
            return false;
        }

        _isExplicitReadStateChangeRunning = true;

        try
        {
            // Wait for automatic read marking already triggered by selection.
            await _readStateGate.WaitAsync(cancellationToken);

            try
            {
                foreach (var message in selection)
                {
                    if (!ReferenceEquals(_selectedFolder, folder) ||
                        IsLoading ||
                        !Messages.Contains(message))
                    {
                        return false;
                    }

                    await SetMessageUnreadStateCoreAsync(
                        folder, message, desiredUnread, cancellationToken);
                }

                return true;
            }
            finally
            {
                _readStateGate.Release();
            }
        }
        finally
        {
            _isExplicitReadStateChangeRunning = false;
        }
    }

    private async Task SetMessageUnreadStateCoreAsync(
        MailFolderItemViewModel folder,
        MailMessageItemViewModel message,
        bool desiredUnread,
        CancellationToken cancellationToken = default)
    {
        if (message.IsUnread == desiredUnread || message.UniqueId == 0)
        {
            return;
        }

        if (desiredUnread)
        {
            await _mailDataSource.MarkAsUnreadAsync(
                folder.FolderId, message.UniqueId, cancellationToken);
        }
        else
        {
            await _mailDataSource.MarkAsReadAsync(
                folder.FolderId, message.UniqueId, cancellationToken);
        }

        if (message.IsUnread == desiredUnread)
        {
            return;
        }

        if (desiredUnread)
        {
            message.MarkAsUnread();
            folder.IncrementUnreadCount();
        }
        else
        {
            message.MarkAsRead();
            folder.DecrementUnreadCount();
        }
    }

    public Task<bool> DeleteMessageAsync(
        MailMessageItemViewModel message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            message);

        return DeleteMessagesAsync(
            new[] { message },
            cancellationToken);
    }

    public async Task<bool> DeleteMessagesAsync(
        IReadOnlyList<MailMessageItemViewModel> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            messages);

        var folder =
            _selectedFolder;

        if (folder is null ||
            IsLoading ||
            IsLoadingMoreMessages ||
            messages.Count == 0)
        {
            return false;
        }

        var messagesToDelete =
            NormalizeMessages(
                messages);

        if (messagesToDelete.Count == 0)
        {
            return false;
        }

        var uniqueIds =
            messagesToDelete
                .Select(
                    message =>
                        message.UniqueId)
                .ToList();

        if (!TryBeginMailMoveOperation())
        {
            return false;
        }

        try
        {
            var moveResult =
                await _mailDataSource
                    .MoveToTrashAsync(
                        folder.FolderId,
                        uniqueIds,
                        cancellationToken);

            SetLastMoveOperation(
                moveResult);

            await ReloadAsync(
                cancellationToken);

            return true;
        }
        finally
        {
            EndMailMoveOperation();
        }
    }

    public Task<bool> DeleteMessagePermanentlyAsync(
        MailMessageItemViewModel message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            message);

        return DeleteMessagesPermanentlyAsync(
            new[] { message },
            cancellationToken);
    }

    public async Task<bool> DeleteMessagesPermanentlyAsync(
        IReadOnlyList<MailMessageItemViewModel> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            messages);

        var trashFolder =
            _selectedFolder;

        if (trashFolder is null ||
            !IsTrashFolderSelected ||
            IsLoading ||
            IsLoadingMoreMessages ||
            IsMailSynchronizationRunning ||
            messages.Count == 0)
        {
            return false;
        }

        if (!_uidValidityByFolder.TryGetValue(
                trashFolder.FolderId,
                out var expectedUidValidity) ||
            expectedUidValidity == 0)
        {
            return false;
        }

        var messagesToDelete =
            NormalizeMessages(
                messages);

        if (messagesToDelete.Count == 0)
        {
            return false;
        }

        var uniqueIds =
            messagesToDelete
                .Select(
                    message =>
                        message.UniqueId)
                .ToList();

        if (!TryBeginMailMoveOperation())
        {
            return false;
        }

        try
        {
            await _mailPermanentDeleteService
                .DeletePermanentlyAsync(
                    trashFolder.FolderId,
                    expectedUidValidity,
                    uniqueIds,
                    cancellationToken);

            SetLastMoveOperation(
                null);

            await ReloadAsync(
                cancellationToken);

            return true;
        }
        catch
        {
            SetLastMoveOperation(
                null);

            try
            {
                await ReloadAsync(
                    CancellationToken.None);
            }
            catch
            {
            }

            throw;
        }
        finally
        {
            EndMailMoveOperation();
        }
    }

    public async Task<bool> MoveMessagesAsync(
        IReadOnlyList<MailMessageItemViewModel> messages,
        MailFolderItemViewModel targetFolder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            messages);

        ArgumentNullException.ThrowIfNull(
            targetFolder);

        var sourceFolder =
            _selectedFolder;

        if (sourceFolder is null ||
            IsLoading ||
            IsLoadingMoreMessages ||
            messages.Count == 0 ||
            !MailFolders.Contains(
                targetFolder))
        {
            return false;
        }

        if (string.Equals(
                sourceFolder.FolderId,
                targetFolder.FolderId,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var messagesToMove =
            NormalizeMessages(
                messages);

        if (messagesToMove.Count == 0)
        {
            return false;
        }

        var uniqueIds =
            messagesToMove
                .Select(
                    message =>
                        message.UniqueId)
                .ToList();

        if (!TryBeginMailMoveOperation())
        {
            return false;
        }

        try
        {
            var moveResult =
                await _mailDataSource
                    .MoveMessagesAsync(
                        sourceFolder.FolderId,
                        targetFolder.FolderId,
                        uniqueIds,
                        cancellationToken);

            SetLastMoveOperation(
                moveResult);

            await ReloadAsync(
                cancellationToken);

            return true;
        }
        finally
        {
            EndMailMoveOperation();
        }
    }

    public async Task<bool> CopyMessagesAsync(
        IReadOnlyList<MailMessageItemViewModel> messages,
        MailFolderItemViewModel targetFolder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(targetFolder);

        var sourceFolder = _selectedFolder;

        if (sourceFolder is null ||
            IsLoading ||
            IsLoadingMoreMessages ||
            IsMailSynchronizationRunning ||
            messages.Count == 0 ||
            !MailFolders.Contains(targetFolder) ||
            string.Equals(sourceFolder.FolderId, targetFolder.FolderId,
                StringComparison.OrdinalIgnoreCase) ||
            messages.Any(message => message is null ||
                message.UniqueId == 0 || !Messages.Contains(message)) ||
            !_uidValidityByFolder.TryGetValue(
                sourceFolder.FolderId, out var expectedUidValidity) ||
            expectedUidValidity == 0)
        {
            return false;
        }

        var uniqueIds = NormalizeMessages(messages)
            .Select(message => message.UniqueId)
            .ToList();

        if (uniqueIds.Count == 0 || !TryBeginMailMoveOperation())
        {
            return false;
        }

        try
        {
            // COPY has no undo snapshot. Do not undo an older MOVE instead.
            InvalidateMoveUndoForCopy();

            await _mailDataSource.CopyMessagesAsync(
                sourceFolder.FolderId,
                targetFolder.FolderId,
                expectedUidValidity,
                uniqueIds,
                cancellationToken);

            await ReloadAsync(cancellationToken);
            return true;
        }
        catch
        {
            // The server may have accepted some or all copies.
            // Refresh the folder counts, but never automatically retry COPY.
            try
            {
                await ReloadAsync(CancellationToken.None);
            }
            catch
            {
            }

            throw;
        }
        finally
        {
            EndMailMoveOperation();
        }
    }

    internal void InvalidateMoveUndoForCopy()
    {
        SetLastMoveOperation(null);
    }

    public async Task<bool> UndoLastMoveAsync(
        CancellationToken cancellationToken = default)
    {
        var operation =
            _lastMoveOperation;

        if (operation is null ||
            !operation.CanUndo ||
            IsLoading ||
            IsLoadingMoreMessages)
        {
            return false;
        }

        var targetUniqueIds =
            operation.TargetUniqueIds;

        if (targetUniqueIds.Count == 0)
        {
            return false;
        }

        if (!TryBeginMailMoveOperation())
        {
            return false;
        }

        try
        {
            await _mailDataSource
                .MoveMessagesAsync(
                    operation.TargetFolderId,
                    operation.SourceFolderId,
                    targetUniqueIds,
                    cancellationToken);

            SetLastMoveOperation(
                null);

            await ReloadAsync(
                cancellationToken);

            return true;
        }
        finally
        {
            EndMailMoveOperation();
        }
    }

    public async Task<bool> RestoreMessagesFromTrashAsync(
        IReadOnlyList<MailMessageItemViewModel> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            messages);

        var trashFolder =
            _selectedFolder;

        if (trashFolder is null ||
            !IsTrashFolderSelected ||
            IsLoading ||
            IsLoadingMoreMessages ||
            messages.Count == 0)
        {
            return false;
        }

        var messagesToRestore =
            NormalizeMessages(
                messages);

        if (messagesToRestore.Count == 0)
        {
            return false;
        }

        var uniqueIds =
            messagesToRestore
                .Select(
                    message =>
                        message.UniqueId)
                .ToList();

        var restoreTargetFolderId =
            GetRestoreTargetFolderId(
                trashFolder,
                uniqueIds);

        if (string.IsNullOrWhiteSpace(
                restoreTargetFolderId))
        {
            return false;
        }

        if (!TryBeginMailMoveOperation())
        {
            return false;
        }

        try
        {
            await _mailDataSource
                .MoveMessagesAsync(
                    trashFolder.FolderId,
                    restoreTargetFolderId,
                    uniqueIds,
                    cancellationToken);

            LastSpamClassification = null;
            RemoveRestoredMessagesFromLastMove(
                trashFolder.FolderId,
                uniqueIds);

            await ReloadAsync(
                cancellationToken);

            return true;
        }
        finally
        {
            EndMailMoveOperation();
        }
    }

    private bool TryBeginMailMoveOperation()
    {
        if (IsLoadingMoreMessages || _isExplicitReadStateChangeRunning)
        {
            return false;
        }

        var previousState =
            Interlocked.CompareExchange(
                ref _mailMoveOperationState,
                1,
                0);

        if (previousState != 0)
        {
            return false;
        }

        OnPropertyChanged(
            nameof(CanUndoLastMove));

        OnPropertyChanged(
            nameof(CanLoadMoreMessages));

        return true;
    }

    private void EndMailMoveOperation()
    {
        Interlocked.Exchange(
            ref _mailMoveOperationState,
            0);

        OnPropertyChanged(
            nameof(CanUndoLastMove));

        OnPropertyChanged(
            nameof(CanLoadMoreMessages));
    }

    private bool TryBeginSynchronization()
    {
        if (IsLoadingMoreMessages || _isExplicitReadStateChangeRunning)
        {
            return false;
        }

        var previousState =
            Interlocked.CompareExchange(
                ref _mailSynchronizationOperationState,
                1,
                0);

        if (previousState == 0)
        {
            OnPropertyChanged(
                nameof(CanLoadMoreMessages));

            return true;
        }

        return false;
    }

    private void EndSynchronization()
    {
        Interlocked.Exchange(
            ref _mailSynchronizationOperationState,
            0);

        OnPropertyChanged(
            nameof(CanLoadMoreMessages));
    }

    private bool TryBeginMessagePageLoad()
    {
        if (IsMailSynchronizationRunning ||
            IsMailMoveOperationRunning ||
            _isExplicitReadStateChangeRunning)
        {
            return false;
        }

        var previousState =
            Interlocked.CompareExchange(
                ref _messagePageLoadOperationState,
                1,
                0);

        if (previousState != 0)
        {
            return false;
        }

        OnPropertyChanged(
            nameof(IsLoadingMoreMessages));

        OnPropertyChanged(
            nameof(CanLoadMoreMessages));

        OnPropertyChanged(
            nameof(CanUndoLastMove));

        return true;
    }

    private void EndMessagePageLoad()
    {
        Interlocked.Exchange(
            ref _messagePageLoadOperationState,
            0);

        OnPropertyChanged(
            nameof(IsLoadingMoreMessages));

        OnPropertyChanged(
            nameof(CanLoadMoreMessages));

        OnPropertyChanged(
            nameof(CanUndoLastMove));
    }

    private string? GetRestoreTargetFolderId(
        MailFolderItemViewModel trashFolder,
        IReadOnlyList<uint> uniqueIds)
    {
        var operation =
            _lastMoveOperation;

        if (operation is not null &&
            operation.CanUndo &&
            string.Equals(
                operation.TargetFolderId,
                trashFolder.FolderId,
                StringComparison.OrdinalIgnoreCase))
        {
            var knownTargetUniqueIds =
                operation
                    .UidMappings
                    .Select(
                        mapping =>
                            mapping.TargetUniqueId)
                    .ToHashSet();

            var allMessagesHaveKnownOrigin =
                uniqueIds.All(
                    knownTargetUniqueIds.Contains);

            var originalFolderStillExists =
                MailFolders.Any(
                    folder =>
                        string.Equals(
                            folder.FolderId,
                            operation.SourceFolderId,
                            StringComparison.OrdinalIgnoreCase));

            if (allMessagesHaveKnownOrigin &&
                originalFolderStillExists)
            {
                return operation.SourceFolderId;
            }
        }

        return MailFolders
            .FirstOrDefault(
                folder =>
                    string.Equals(
                        folder.DisplayName,
                        "Posteingang",
                        StringComparison.OrdinalIgnoreCase))
            ?.FolderId;
    }

    private void RemoveRestoredMessagesFromLastMove(
        string trashFolderId,
        IReadOnlyList<uint> restoredUniqueIds)
    {
        var operation =
            _lastMoveOperation;

        if (operation is null ||
            !string.Equals(
                operation.TargetFolderId,
                trashFolderId,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var restoredIds =
            restoredUniqueIds
                .ToHashSet();

        var remainingMappings =
            operation
                .UidMappings
                .Where(
                    mapping =>
                        !restoredIds.Contains(
                            mapping.TargetUniqueId))
                .ToList();

        if (remainingMappings.Count == 0)
        {
            SetLastMoveOperation(
                null);

            return;
        }

        SetLastMoveOperation(
            new MailMoveResult(
                SourceFolderId:
                    operation.SourceFolderId,

                TargetFolderId:
                    operation.TargetFolderId,

                UidMappings:
                    remainingMappings));
    }

    private void InvalidateLastMoveForFolderIdentityChange(
        string folderId)
    {
        var operation =
            _lastMoveOperation;

        if (operation is null)
        {
            return;
        }

        var sourceFolderChanged =
            string.Equals(
                operation.SourceFolderId,
                folderId,
                StringComparison.OrdinalIgnoreCase);

        var targetFolderChanged =
            string.Equals(
                operation.TargetFolderId,
                folderId,
                StringComparison.OrdinalIgnoreCase);

        if (!sourceFolderChanged &&
            !targetFolderChanged)
        {
            return;
        }

        SetLastMoveOperation(
            null);
    }

    private void NotifySelectedFolderActionStateChanged()
    {
        OnPropertyChanged(
            nameof(IsTrashFolderSelected));

        OnPropertyChanged(
            nameof(MessageActionToolTip));

        OnPropertyChanged(
            nameof(MessageActionGlyph));
    }

    private List<MailMessageItemViewModel> NormalizeMessages(
        IReadOnlyList<MailMessageItemViewModel> messages)
    {
        return messages
            .Where(
                message =>
                    message is not null &&
                    message.UniqueId > 0 &&
                    Messages.Contains(
                        message))
            .GroupBy(
                message =>
                    message.UniqueId)
            .Select(
                group =>
                    group.First())
            .ToList();
    }

    private void SetLastMoveOperation(
        MailMoveResult? operation)
    {
        LastSpamClassification = null;
        _lastMoveOperation =
            operation?.CanUndo == true
                ? operation
                : null;

        OnPropertyChanged(
            nameof(CanUndoLastMove));
    }

    private async Task InitializeCoreAsync(
        string? preferredFolderId,
        uint? preferredMessageUniqueId,
        string? preferredMessageId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Mailbox initialization started.");

        var isConnectionRecovery =
            ConnectionState ==
            MailConnectionState.Offline;

        BeginLoading(
            "Postfach wird geladen …",
            isConnectionRecovery
                ? "Verbindung wird wiederhergestellt …"
                : "Verbindung wird hergestellt …");

        MailFolders.Clear();
        Messages.Clear();

        _uidValidityByFolder.Clear();

        ResetMessagePagingState();

        _selectedFolder =
            null;

        OnPropertyChanged(
            nameof(SelectedFolder));

        NotifySelectedFolderActionStateChanged();

        SetSelectedMessageWithoutReadMarking(
            null);

        try
        {
            var folders =
                await _mailDataSource
                    .GetFoldersAsync(
                        cancellationToken);

            _logger.LogInformation(
                "Mailbox initialization retrieved {FolderCount} folders.",
                folders.Count);

            foreach (var folder in folders)
            {
                MailFolders.Add(
                    CreateFolderViewModel(
                        folder));
            }

            _selectedFolder =
                !string.IsNullOrWhiteSpace(
                    preferredFolderId)
                    ? MailFolders.FirstOrDefault(
                        folder =>
                            string.Equals(
                                folder.FolderId,
                                preferredFolderId,
                                StringComparison.OrdinalIgnoreCase))
                    : null;

            _selectedFolder ??=
                MailFolders.FirstOrDefault();

            ResetMessagePagingState();

            OnPropertyChanged(
                nameof(SelectedFolder));

            NotifySelectedFolderActionStateChanged();

            _isInitialized =
                true;

            if (_selectedFolder is null)
            {
                SetSuccessfulLoadConnectionState();

                IsLoading =
                    false;

                HasMoreMessages =
                    false;

                IsEmptyFolder =
                    true;

                return;
            }

            await LoadFolderMessagesAsync(
                _selectedFolder,
                preferredMessageUniqueId,
                preferredMessageId,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Mailbox initialization was cancelled.");

            IsLoading =
                false;
        }
        catch (Exception ex)
        {
            LogMailOperationFailure(
                "Mailbox initialization",
                ex);

            _isInitialized =
                false;

            IsLoading =
                false;

            HasMoreMessages =
                false;

            SetErrorState(
                ex);
        }
        finally
        {
            _logger.LogInformation(
                "Mailbox initialization ended. ConnectionState={ConnectionState}.",
                ConnectionState);
        }
    }

    private async Task LoadFolderMessagesAsync(
        MailFolderItemViewModel folder,
        uint? preferredMessageUniqueId = null,
        string? preferredMessageId = null,
        CancellationToken cancellationToken = default)
    {
        var previousSource =
            _folderLoadCancellationSource;

        previousSource?.Cancel();

        var loadSource =
            CancellationTokenSource
                .CreateLinkedTokenSource(
                    cancellationToken);

        _folderLoadCancellationSource =
            loadSource;

        previousSource?.Dispose();

        var token =
            loadSource.Token;

        ResetMessagePagingState();

        BeginLoading(
            $"E-Mails aus „{folder.DisplayName}“ werden geladen …",
            "Synchronisieren …");

        Messages.Clear();

        SetSelectedMessageWithoutReadMarking(
            null);

        try
        {
            var stateSnapshot =
                await _mailMessageStateSource
                    .GetMessageStatesAsync(
                        folder.FolderId,
                        maximumMessageCount:
                            MessagePageSize,
                        cancellationToken:
                            token);

            token.ThrowIfCancellationRequested();

            ValidateStateSnapshot(
                folder,
                stateSnapshot);

            var uidValidityChanged =
                HasUidValidityChanged(
                    folder.FolderId,
                    stateSnapshot.UidValidity);

            if (uidValidityChanged)
            {
                InvalidateLastMoveForFolderIdentityChange(
                    folder.FolderId);
            }

            _uidValidityByFolder[
                folder.FolderId] =
                    stateSnapshot.UidValidity;

            var messages =
                await _mailDataSource
                    .GetMessagesAsync(
                        folder.FolderId,
                        maximumMessageCount:
                            MessagePageSize,
                        cancellationToken:
                            token);

            token.ThrowIfCancellationRequested();

            foreach (var message in messages)
            {
                Messages.Add(
                    CreateMessageViewModel(
                        message));
            }

            MailMessageItemViewModel?
                preferredMessage = null;

            if (preferredMessageUniqueId.HasValue &&
                !uidValidityChanged)
            {
                preferredMessage =
                    Messages.FirstOrDefault(
                        message =>
                            IsSameMessageIdentity(
                                message,
                                preferredMessageUniqueId.Value,
                                preferredMessageId));
            }

            SetSelectedMessageWithoutReadMarking(
                preferredMessage);

            IsEmptyFolder =
                Messages.Count == 0;

            UpdateHasMoreMessages();

            SetSuccessfulLoadConnectionState();
        }
        catch (OperationCanceledException)
            when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(
                    _folderLoadCancellationSource,
                    loadSource))
            {
                LogMailOperationFailure(
                    "Folder message loading",
                    ex);

                HasMoreMessages =
                    false;

                SetErrorState(
                    ex);
            }
        }
        finally
        {
            var isCurrentLoad =
                ReferenceEquals(
                    _folderLoadCancellationSource,
                    loadSource);

            if (isCurrentLoad)
            {
                _folderLoadCancellationSource =
                    null;

                IsLoading =
                    false;
            }

            loadSource.Dispose();
        }
    }

    private static void ValidateStateSnapshot(
        MailFolderItemViewModel folder,
        MailFolderMessageStateSnapshot snapshot)
    {
        if (!string.Equals(
                folder.FolderId,
                snapshot.FolderId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Der serverseitige Ordnerzustand konnte nicht eindeutig zugeordnet werden.");
        }

        if (snapshot.UidValidity == 0)
        {
            throw new InvalidOperationException(
                "Der Mailserver hat keine gültige UIDVALIDITY für den Ordner geliefert.");
        }
    }

    private bool HasUidValidityChanged(
        string folderId,
        uint currentUidValidity)
    {
        return _uidValidityByFolder.TryGetValue(
                   folderId,
                   out var previousUidValidity) &&
               previousUidValidity !=
                   currentUidValidity;
    }

    private bool DoesStateSnapshotMatchLoadedPrefix(
        MailFolderMessageStateSnapshot snapshot)
    {
        if (snapshot.Messages.Count !=
            Messages.Count)
        {
            return false;
        }

        for (var index = 0;
             index < Messages.Count;
             index++)
        {
            if (snapshot.Messages[index].UniqueId !=
                Messages[index].UniqueId)
            {
                return false;
            }
        }

        return true;
    }

    private bool RequiresFullMessageReload(
        string folderId,
        MailFolderMessageStateSnapshot snapshot)
    {
        if (!string.Equals(
                folderId,
                snapshot.FolderId,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_uidValidityByFolder.TryGetValue(
                folderId,
                out var previousUidValidity) &&
            previousUidValidity !=
                snapshot.UidValidity)
        {
            return true;
        }

        if (Messages.Count !=
            snapshot.Messages.Count)
        {
            return true;
        }

        var statesByUniqueId =
            snapshot
                .Messages
                .GroupBy(
                    state =>
                        state.UniqueId)
                .ToDictionary(
                    group =>
                        group.Key,
                    group =>
                        group.First());

        if (statesByUniqueId.Count !=
            snapshot.Messages.Count)
        {
            return true;
        }

        foreach (var message in Messages)
        {
            if (!statesByUniqueId.ContainsKey(
                    message.UniqueId))
            {
                return true;
            }
        }

        return false;
    }

    private void SynchronizeMessageReadStates(
        IReadOnlyList<MailMessageStateData> states)
    {
        var statesByUniqueId =
            states
                .GroupBy(
                    state =>
                        state.UniqueId)
                .ToDictionary(
                    group =>
                        group.Key,
                    group =>
                        group.First());

        foreach (var message in Messages)
        {
            if (!statesByUniqueId.TryGetValue(
                    message.UniqueId,
                    out var state))
            {
                continue;
            }

            if (message.IsUnread ==
                state.IsUnread)
            {
                continue;
            }

            if (state.IsUnread)
            {
                message.MarkAsUnread();
            }
            else
            {
                message.MarkAsRead();
            }
        }
    }

    private void SynchronizeFolderCollection(
        IReadOnlyList<MailFolderData> serverFolders)
    {
        var selectedFolderId =
            _selectedFolder?.FolderId;

        var serverFolderIds =
            serverFolders
                .Select(
                    folder =>
                        folder.FolderId)
                .ToHashSet(
                    StringComparer.OrdinalIgnoreCase);

        var removedUidValidityEntries =
            _uidValidityByFolder
                .Keys
                .Where(
                    folderId =>
                        !serverFolderIds.Contains(
                            folderId))
                .ToList();

        foreach (var folderId in
                 removedUidValidityEntries)
        {
            _uidValidityByFolder.Remove(
                folderId);
        }

        for (var index = MailFolders.Count - 1;
             index >= 0;
             index--)
        {
            if (!serverFolderIds.Contains(
                    MailFolders[index].FolderId))
            {
                MailFolders.RemoveAt(
                    index);
            }
        }

        for (var targetIndex = 0;
             targetIndex < serverFolders.Count;
             targetIndex++)
        {
            var serverFolder =
                serverFolders[targetIndex];

            var existingFolder =
                MailFolders.FirstOrDefault(
                    folder =>
                        string.Equals(
                            folder.FolderId,
                            serverFolder.FolderId,
                            StringComparison.OrdinalIgnoreCase));

            if (existingFolder is null)
            {
                existingFolder =
                    CreateFolderViewModel(
                        serverFolder);

                MailFolders.Insert(
                    Math.Min(
                        targetIndex,
                        MailFolders.Count),
                    existingFolder);
            }
            else
            {
                existingFolder.UpdateState(
                    serverFolder.HeaderSubtitle,
                    serverFolder.UnreadCount,
                    serverFolder.MessageCount);

                existingFolder.UpdateSpamFolderRole(serverFolder.IsSpamFolder);

                var currentIndex =
                    MailFolders.IndexOf(
                        existingFolder);

                if (currentIndex !=
                        targetIndex &&
                    currentIndex >= 0 &&
                    targetIndex <
                        MailFolders.Count)
                {
                    MailFolders.Move(
                        currentIndex,
                        targetIndex);
                }
            }
        }

        var synchronizedSelectedFolder =
            !string.IsNullOrWhiteSpace(
                selectedFolderId)
                ? MailFolders.FirstOrDefault(
                    folder =>
                        string.Equals(
                            folder.FolderId,
                            selectedFolderId,
                            StringComparison.OrdinalIgnoreCase))
                : null;

        synchronizedSelectedFolder ??=
            MailFolders.FirstOrDefault();

        if (ReferenceEquals(
                _selectedFolder,
                synchronizedSelectedFolder))
        {
            return;
        }

        ResetMessagePagingState();

        _selectedFolder =
            synchronizedSelectedFolder;

        OnPropertyChanged(
            nameof(SelectedFolder));

        NotifySelectedFolderActionStateChanged();
    }

    private void SynchronizeMessageCollection(
        IReadOnlyList<MailMessageData> serverMessages)
    {
        var selectedMessageUniqueId =
            _selectedMessage?.UniqueId;

        var selectedMessageId =
            _selectedMessage?.MessageId;

        for (var index = Messages.Count - 1;
             index >= 0;
             index--)
        {
            var localMessage =
                Messages[index];

            var stillExists =
                serverMessages.Any(
                    serverMessage =>
                        IsSameMessageIdentity(
                            localMessage,
                            serverMessage.UniqueId,
                            serverMessage.MessageId));

            if (!stillExists)
            {
                Messages.RemoveAt(
                    index);
            }
        }

        for (var targetIndex = 0;
             targetIndex < serverMessages.Count;
             targetIndex++)
        {
            var serverMessage =
                serverMessages[targetIndex];

            var existingMessage =
                Messages.FirstOrDefault(
                    message =>
                        IsSameMessageIdentity(
                            message,
                            serverMessage.UniqueId,
                            serverMessage.MessageId));

            if (existingMessage is null)
            {
                existingMessage =
                    CreateMessageViewModel(
                        serverMessage);

                Messages.Insert(
                    Math.Min(
                        targetIndex,
                        Messages.Count),
                    existingMessage);
            }
            else
            {
                UpdateMessageReadState(
                    existingMessage,
                    serverMessage);

                var currentIndex =
                    Messages.IndexOf(
                        existingMessage);

                if (currentIndex !=
                        targetIndex &&
                    currentIndex >= 0 &&
                    targetIndex <
                        Messages.Count)
                {
                    Messages.Move(
                        currentIndex,
                        targetIndex);
                }
            }
        }

        if (!selectedMessageUniqueId.HasValue)
        {
            if (_selectedMessage is not null &&
                !Messages.Contains(
                    _selectedMessage))
            {
                SetSelectedMessageWithoutReadMarking(
                    null);
            }

            return;
        }

        var synchronizedSelectedMessage =
            Messages.FirstOrDefault(
                message =>
                    IsSameMessageIdentity(
                        message,
                        selectedMessageUniqueId.Value,
                        selectedMessageId));

        if (ReferenceEquals(
                _selectedMessage,
                synchronizedSelectedMessage))
        {
            return;
        }

        SetSelectedMessageWithoutReadMarking(
            synchronizedSelectedMessage);
    }

    private static MailFolderItemViewModel
        CreateFolderViewModel(
            MailFolderData folder)
    {
        return new MailFolderItemViewModel(
            folderId:
                folder.FolderId,

            displayName:
                folder.DisplayName,

            headerSubtitle:
                folder.HeaderSubtitle,

            unreadCount:
                folder.UnreadCount,

            hasSeparatorAfter:
                folder.HasSeparatorAfter,

            messageCount:
                folder.MessageCount,

            isSpamFolder:
                folder.IsSpamFolder);
    }

    private static MailMessageItemViewModel
        CreateMessageViewModel(
            MailMessageData message)
    {
        return MailMessageItemViewModelFactory
            .Create(
                message);
    }

    private static void UpdateMessageReadState(
        MailMessageItemViewModel localMessage,
        MailMessageData serverMessage)
    {
        if (localMessage.IsUnread ==
            serverMessage.IsUnread)
        {
            return;
        }

        if (serverMessage.IsUnread)
        {
            localMessage.MarkAsUnread();
        }
        else
        {
            localMessage.MarkAsRead();
        }
    }

    private static bool IsSameMessageIdentity(
        MailMessageItemViewModel message,
        uint uniqueId,
        string? messageId)
    {
        if (message.UniqueId !=
            uniqueId)
        {
            return false;
        }

        var existingMessageId =
            NormalizeMessageId(
                message.MessageId);

        var incomingMessageId =
            NormalizeMessageId(
                messageId);

        if (existingMessageId is null &&
            incomingMessageId is null)
        {
            return true;
        }

        return string.Equals(
            existingMessageId,
            incomingMessageId,
            StringComparison.Ordinal);
    }

    private static string? NormalizeMessageId(
        string? messageId)
    {
        if (string.IsNullOrWhiteSpace(
                messageId))
        {
            return null;
        }

        return messageId.Trim();
    }

    private void SetSelectedMessageWithoutReadMarking(
        MailMessageItemViewModel? message)
    {
        _suppressAutomaticReadMarking =
            true;

        try
        {
            SelectedMessage =
                message;
        }
        finally
        {
            _suppressAutomaticReadMarking =
                false;
        }
    }

    private async Task MarkMessageAsReadAsync(
        MailFolderItemViewModel folder,
        MailMessageItemViewModel message)
    {
        if (!message.IsUnread || message.UniqueId == 0)
        {
            return;
        }

        await _readStateGate.WaitAsync();

        try
        {
            if (!ReferenceEquals(_selectedFolder, folder) ||
                !Messages.Contains(message))
            {
                return;
            }

            await SetMessageUnreadStateCoreAsync(
                folder, message, desiredUnread: false);
        }
        catch
        {
            // Automatic read marking must not interrupt message preview.
        }
        finally
        {
            _readStateGate.Release();
        }
    }

    private void ResetMessagePagingState()
    {
        _loadedMessageLimit =
            MessagePageSize;

        HasMoreMessages =
            false;
    }

    private void UpdateHasMoreMessages()
    {
        var folder =
            _selectedFolder;

        HasMoreMessages =
            folder is not null &&
            folder.MessageCount >
                Messages.Count;
    }

    private void BeginLoading(
        string loadingMessage,
        string connectionStatus)
    {
        HasLoadError =
            false;

        LoadErrorMessage =
            string.Empty;

        IsEmptyFolder =
            false;

        LoadingMessage =
            loadingMessage;

        ConnectionState =
            MailConnectionState.Connecting;

        ConnectionStatusText =
            connectionStatus;

        IsLoading =
            true;
    }

    private void SetSuccessfulLoadConnectionState()
    {
        HasLoadError =
            false;

        LoadErrorMessage =
            string.Empty;

        if (MailboxConnectivityState
            .IsOfflineCacheActive)
        {
            ConnectionState =
                MailConnectionState.Offline;

            ConnectionStatusText =
                "Offline – lokale Daten";

            return;
        }

        ConnectionState =
            MailConnectionState.Connected;

        ConnectionStatusText =
            "Verbunden";
    }

    private void LogMailOperationFailure(
        string operation,
        Exception exception)
    {
        switch (exception)
        {
            case MailKit.Security.AuthenticationException:
                _logger.LogWarning(
                    exception,
                    "{Operation} failed because authentication is required.",
                    operation);
                break;

            case SslHandshakeException:
                _logger.LogError(
                    exception,
                    "{Operation} failed because the TLS handshake could not be completed.",
                    operation);
                break;

            case SocketException:
            case IOException:
                _logger.LogWarning(
                    exception,
                    "{Operation} failed because the mail server or network is unavailable.",
                    operation);
                break;

            default:
                _logger.LogError(
                    exception,
                    "{Operation} failed unexpectedly.",
                    operation);
                break;
        }
    }

    private void SetErrorState(
        Exception exception)
    {
        SetConnectionErrorState(
            exception,
            showLoadError:
                true);
    }

    private void SetSynchronizationErrorState(
        Exception exception)
    {
        SetConnectionErrorState(
            exception,
            showLoadError:
                false);
    }

    private void SetConnectionErrorState(
        Exception exception,
        bool showLoadError)
    {
        HasLoadError =
            showLoadError;

        if (showLoadError)
        {
            IsEmptyFolder =
                false;
        }

        string errorMessage;

        switch (exception)
        {
            case MailKit.Security.AuthenticationException:
                ConnectionState =
                    MailConnectionState.AuthenticationRequired;

                ConnectionStatusText =
                    "Anmeldung erforderlich";

                errorMessage =
                    "Die gespeicherten Zugangsdaten wurden vom Mailserver nicht akzeptiert. " +
                    "Bitte melden Sie das Konto ab und anschließend erneut an.";
                break;

            case SslHandshakeException:
                ConnectionState =
                    MailConnectionState.SecurityError;

                ConnectionStatusText =
                    "Sicherheitsfehler";

                errorMessage =
                    "Die sichere Verbindung zum Mailserver konnte nicht geprüft werden. " +
                    "Aus Sicherheitsgründen wurde die Verbindung abgebrochen.";
                break;

            case SocketException:
            case IOException:
                ConnectionState =
                    MailConnectionState.Offline;

                ConnectionStatusText =
                    "Offline";

                errorMessage =
                    "Der Mailserver ist momentan nicht erreichbar. " +
                    "Bitte prüfen Sie Ihre Internetverbindung.";
                break;

            default:
                ConnectionState =
                    MailConnectionState.Error;

                ConnectionStatusText =
                    "Verbindungsfehler";

                errorMessage =
                    "Die E-Mail-Daten konnten momentan nicht geladen werden. " +
                    "Bitte versuchen Sie es erneut.";
                break;
        }

        LoadErrorMessage =
            showLoadError
                ? errorMessage
                : string.Empty;
    }

    private void CancelCurrentFolderLoad()
    {
        var source =
            _folderLoadCancellationSource;

        _folderLoadCancellationSource =
            null;

        if (source is null)
        {
            return;
        }

        source.Cancel();
        source.Dispose();
    }
}