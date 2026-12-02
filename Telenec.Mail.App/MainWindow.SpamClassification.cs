using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using Telenec.Mail.App.Models;
using Telenec.Mail.App.Services.Mail;
using Telenec.Mail.App.Services.Storage;

namespace Telenec.Mail.App;

public partial class MainWindow
{
    private bool CanStartSpamOperation =>
        !_isMessageMoveFromUiRunning &&
        !_isReadStateChangeRunning &&
        !_isAccountOperationInProgress &&
        !_isLoggingOut &&
        !_isEmptyTrashOperationRunning &&
        !_searchIsRunning &&
        !_searchMutationIsRunning &&
        !_searchResultIsLoading &&
        !_searchAttachmentDownloadRunning &&
        !_searchDragInProgress &&
        !_viewModel.IsLoading &&
        !_viewModel.IsLoadingMoreMessages &&
        !MailboxConnectivityState.IsOfflineCacheActive;

    private async Task ClassifySpamSendersFromUiAsync(
        IReadOnlyList<MailSearchHitData> hits,
        bool markAsSpam,
        Func<bool> selectionIsCurrent)
    {
        if (!CanStartSpamOperation || hits.Count == 0 || !selectionIsCurrent())
        {
            return;
        }

        var addresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in hits)
        {
            if (!SpamSenderStore.TryNormalizeSenderAddress(hit.SenderAddress, out var address))
            {
                MessageBox.Show(this, "Mindestens eine Nachricht besitzt keine eindeutige Absenderadresse.",
                    "Telenec Mail", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            addresses.Add(address);
        }

        var description = markAsSpam
            ? "Alle Nachrichten der gewählten Absender im Posteingang sowie ausdrücklich ausgewählte Nachrichten aus anderen Ordnern werden in den Spamordner verschoben. Die Absender werden lokal für dieses Konto gesperrt."
            : "Alle Nachrichten der gewählten Absender im Spamordner werden in den Posteingang verschoben. Die Absender werden aus der lokalen Sperrliste entfernt.";

        if (MessageBox.Show(this,
                $"{addresses.Count} Absender bearbeiten?\n\n{description}",
                markAsSpam ? "Als Spam markieren" : "Kein Spam",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes)
        {
            return;
        }

        if (!CanStartSpamOperation || !selectionIsCurrent())
        {
            return;
        }

        await RunSpamOperationFromUiAsync(async service =>
        {
            if (!selectionIsCurrent())
            {
                throw new InvalidOperationException("Die Nachrichtenauswahl hat sich geändert.");
            }

            var account = await _mailAccountStore.GetActiveAccountAsync()
                ?? throw new InvalidOperationException("Kein aktives Mailkonto.");

            if (!selectionIsCurrent())
            {
                throw new InvalidOperationException("Die Nachrichtenauswahl hat sich geändert.");
            }

            // A new classification supersedes any previous undo, even on an
            // ambiguous server response. Never undo an unrelated older action.
            _viewModel.RememberSpamClassification(null);

            var result = await service.ClassifyAsync(account.AccountId, hits, markAsSpam);
            if (!result.Completed)
            {
                return $"Die Spam-Aktion konnte nicht vollständig bestätigt werden.\n\n" +
                    $"{result.ConfirmedMoves.Count} Verschiebungen wurden bestätigt. " +
                    "Weitere Nachrichten oder die Sperrliste können bereits geändert worden sein. " +
                    "Bitte prüfen Sie die betroffenen Ordner. Es erfolgt keine automatische Wiederholung.";
            }

            _viewModel.RememberSpamClassification(result);
            return null;
        });
    }

    private async Task UndoSpamClassificationFromUiAsync()
    {
        var operation = _viewModel.LastSpamClassification;
        if (operation is null || !CanStartSpamOperation)
        {
            return;
        }

        await RunSpamOperationFromUiAsync(async service =>
        {
            if (!ReferenceEquals(_viewModel.LastSpamClassification, operation))
            {
                return "Die Rückgängig-Information ist nicht mehr aktuell.";
            }

            // Single-use snapshot. A failed reverse MOVE is potentially
            // already committed on the server and must not be repeated.
            _viewModel.RememberSpamClassification(null);
            await service.UndoAsync(operation);
            return null;
        });
    }

    private async Task RunSpamOperationFromUiAsync(
        Func<SpamClassificationService, Task<string?>> action)
    {
        if (!CanStartSpamOperation)
        {
            return;
        }

        _isMessageMoveFromUiRunning = true;
        _searchMutationIsRunning = true;
        var root = Content as UIElement;
        var rootWasEnabled = root?.IsEnabled ?? true;
        var restart = false;
        string? warning = null;

        try
        {
            if (root is not null)
            {
                root.IsEnabled = false;
            }

            SetSearchControlsEnabled(false);
            restart = await PauseAutomaticSynchronizationAsync();

            var service = _serviceProvider.GetRequiredService<SpamClassificationService>();
            warning = await action(service);
        }
        catch
        {
            warning = "Die Spam-Aktion konnte nicht eindeutig abgeschlossen werden.\n\n" +
                "Bitte prüfen Sie die Verbindung und die betroffenen Ordner. " +
                "Eine automatische Wiederholung erfolgt nicht.";
        }
        finally
        {
            try
            {
                await TrySynchronizeAfterSearchMutationAsync();
            }
            finally
            {
                _isMessageMoveFromUiRunning = false;
                _searchMutationIsRunning = false;
                if (root is not null)
                {
                    root.IsEnabled = rootWasEnabled;
                }

                SetSearchControlsEnabled(true);
                UpdateSearchVisualState();
            }

            try
            {
                if (_searchIsActive)
                {
                    await ExecuteSearchAsync();
                }
            }
            finally
            {
                if (restart && IsVisible)
                {
                    StartAutomaticSynchronization();
                }
            }
        }

        if (warning is not null)
        {
            MessageBox.Show(this, warning, "Telenec Mail",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
