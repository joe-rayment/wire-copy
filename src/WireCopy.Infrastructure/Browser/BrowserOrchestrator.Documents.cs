// <copyright file="BrowserOrchestrator.Documents.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.DTOs.Documents;
using WireCopy.Application.Interfaces.Documents;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Documents dropped on the app (workspace-80vp3). A PDF, Word or PowerPoint file is read
/// where it lies, turned into one flow of text, and shown in the reader as a page that
/// exists ONLY in memory. It deliberately never touches <see cref="PageLoadPipeline"/> or
/// <c>CompleteNavigation</c>: those cache the page, prefetch its links and point the live
/// browser at its URL, and none of that may happen to a private document. Nothing in this
/// file logs a path, a file name, a title or any text.
/// </summary>
public partial class BrowserOrchestrator
{
    private readonly IDocumentParser? _documentParser;
    private readonly DocumentShelf _documentShelf;

    // Completed when the shell hands over a document, so the main loop wakes at once
    // instead of on its next half-second tick.
    private TaskCompletionSource _documentSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Page BuildDocumentPage(ParsedDocument document, string path, string? existingUrl)
    {
        var paragraphs = new List<string>(document.Blocks.Count);
        var headings = new List<int>();
        foreach (var block in document.Blocks)
        {
            if (block.Kind == DocumentBlockKind.Heading)
            {
                headings.Add(paragraphs.Count);
            }

            paragraphs.Add(block.Text);
        }

        var format = document.Kind switch
        {
            DocumentKind.Pdf => "PDF",
            DocumentKind.Word => "Word",
            _ => "PowerPoint",
        };
        var info = new DocumentInfo(format, document.PageCount, document.Kind == DocumentKind.PowerPoint, SafeFileName(path), path);
        var title = string.IsNullOrWhiteSpace(document.Title) ? info.FileName : document.Title;
        var content = ReadableContent.CreateWithHeadings(title, paragraphs, headings);
        return Page.CreateDocument(existingUrl ?? PrivateDocuments.NextUrl(), info, content);
    }

    private static string DescribeFailure(DocumentParseFailure? failure, string name) => failure switch
    {
        DocumentParseFailure.NotFound => $"Can't find {name} — it was moved or deleted",
        DocumentParseFailure.AccessDenied => $"The system would not let Wire Copy read {name}",
        DocumentParseFailure.Unsupported =>
            $"Wire Copy reads PDF, Word (.docx) and PowerPoint (.pptx) files — not {ExtensionOf(name)}",
        DocumentParseFailure.PasswordProtected => $"{name} needs a password — Wire Copy can't open protected files",
        DocumentParseFailure.NoText => $"{name} is a scan: pictures of pages with no text to read",
        _ => $"{name} is damaged or is not what its name says — nothing could be read",
    };

    private static string ExtensionOf(string name)
    {
        var extension = Path.GetExtension(name);
        return string.IsNullOrEmpty(extension) ? "this kind of file" : extension.ToLowerInvariant() + " files";
    }

    private static string SafeFileName(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            return string.IsNullOrEmpty(name) ? "the file" : name;
        }
        catch (ArgumentException)
        {
            return "the file";
        }
    }

    private void OnDocumentsWaiting() => _documentSignal.TrySetResult();

    /// <summary>
    /// The gate every command passes while a document is on screen. True when the command
    /// was dealt with here: refreshed from the file, or refused with its one-line reason.
    /// </summary>
    private async Task<bool> TryHandleDocumentCommandAsync(NavigationCommand command, RenderOptions options, CancellationToken cancellationToken)
    {
        var page = _navigationService.CurrentPage;
        if (page?.IsPrivateDocument != true || _navigationService.CurrentContext.ViewMode != ViewMode.Readable)
        {
            return false;
        }

        if (DocumentCommandPolicy.IsRefresh(command.Type))
        {
            await TryRefreshDocumentAsync(page.Url, options, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (DocumentCommandPolicy.IsAllowed(command.Type))
        {
            return false;
        }

        _navigationService.SetStatusMessage(DocumentCommandPolicy.Refusal(command.Type), TimeSpan.FromSeconds(6));
        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Opens every document the shell has handed over. Called at the top of the main loop,
    /// the one place where no modal screen owns the terminal. True when something was opened
    /// or refused, so the loop re-reads its state.
    /// </summary>
    private async Task<bool> OpenWaitingDocumentsAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        if (_shellChannel == null)
        {
            return false;
        }

        if (_documentSignal.Task.IsCompleted)
        {
            _documentSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var paths = new List<string>();
        while (_shellChannel.TryTakeDocument(out var path))
        {
            if (!paths.Contains(path))
            {
                paths.Add(path);
            }
        }

        if (paths.Count == 0)
        {
            return false;
        }

        await OpenDocumentsAsync(paths, options, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Reads each file and shows the first that could be read. A file that could not be read
    /// says why on the status line and leaves the screen where it was.
    /// </summary>
    private async Task OpenDocumentsAsync(IReadOnlyList<string> paths, RenderOptions options, CancellationToken cancellationToken)
    {
        if (_documentParser == null)
        {
            _navigationService.SetStatusMessage("This build cannot read documents", StatusSeverity.Error);
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        Page? first = null;
        var opened = 0;
        string? refusal = null;
        foreach (var path in paths)
        {
            var name = SafeFileName(path);
            _navigationService.SetActivity("document", $"Reading {name}…", priority: 0);
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);

            var parser = _documentParser;
            var result = await Task.Run(() => parser.Parse(path, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (result.Document is { } document)
            {
                var page = BuildDocumentPage(document, path, _documentShelf.FindByPath(path)?.Url);
                _documentShelf.Put(page);
                first ??= page;
                opened++;
            }
            else
            {
                refusal ??= DescribeFailure(result.Failure, name);
            }
        }

        _navigationService.ClearActivity("document");
        if (first != null)
        {
            ShowDocument(first);
        }

        if (refusal != null)
        {
            _navigationService.SetStatusMessage(refusal, TimeSpan.FromSeconds(10), StatusSeverity.Error);
        }
        else if (opened > 1)
        {
            var key = UI.KeyRegistry.KeyFor(CommandType.OpenDocuments);
            _navigationService.SetStatusMessage($"{opened} documents open · in memory only · {key} lists them", TimeSpan.FromSeconds(8));
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts a document on screen in the reader. From a collection, Back returns to the
    /// collection; otherwise Back goes to wherever the user was.
    /// </summary>
    private void ShowDocument(Page page)
    {
        CancelBackgroundLoad();
        _qualityRetryTask = null;
        _qualityRetryUrl = null;

        var mode = _navigationService.CurrentContext.ViewMode;
        if (mode is ViewMode.CollectionItems or ViewMode.CollectionList)
        {
            _navigationService.SaveCollectionReturnPoint();
        }

        _navigationService.NavigateTo(page);
        _navigationService.SetViewMode(ViewMode.Readable);
        _navigationService.SetCacheInfo(false, null);
        _lineCacheManager.InvalidateLineCache();
    }

    /// <summary>
    /// The Documents screen: the documents open this session. Enter reads one, x forgets one.
    /// </summary>
    private async Task OpenDocumentsScreenAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        if (_documentShelf.Count == 0)
        {
            _navigationService.SetStatusMessage(
                "No documents open \u2014 drop a PDF, Word or PowerPoint file on the window to read it privately",
                TimeSpan.FromSeconds(6));
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        var (outcome, page) = await CommandHandlers.DocumentsScreenHandler
            .OpenAsync(_commandContext, _documentShelf, ForgetDocument, _documentSignal.Task, cancellationToken)
            .ConfigureAwait(false);
        Console.Write("\x1b[2J\x1b[H");
        if (outcome == CommandHandlers.DocumentsScreenHandler.Outcome.Open && page != null)
        {
            if (_navigationService.CurrentPage?.Url != page.Url || _navigationService.CurrentContext.ViewMode != ViewMode.Readable)
            {
                ShowDocument(page);
            }
        }
        else if (outcome == CommandHandlers.DocumentsScreenHandler.Outcome.Empty)
        {
            _navigationService.SetStatusMessage("No documents open \u2014 nothing is kept", TimeSpan.FromSeconds(5));
        }

        _lineCacheManager.InvalidateLineCache();
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets a document NOW: off the shelf, out of the history, its rendered lines dropped.
    /// If it is the page on screen the reader leaves it for wherever the user was before.
    /// (Its marks stay — they are one-way hashes, not text — so a late log line still cannot carry it.)
    /// </summary>
    private void ForgetDocument(Page page)
    {
        _documentShelf.Remove(page.Url);
        _navigationService.ForgetPage(page.Url);
        if (_navigationService.CurrentPage?.Url == page.Url)
        {
            if (_navigationService.CanGoBack)
            {
                _navigationService.GoBack();
                _navigationService.ForgetPage(page.Url); // Back parked it on the forward side
            }
            else
            {
                _navigationService.ClearHistory();
                _navigationService.EnterLauncher();
            }
        }

        _lineCacheManager.InvalidateLineCache();
    }

    /// <summary>
    /// A document's address reached a URL entry point (Back to a forgotten page, a refresh).
    /// Shows it from the shelf — the network and the caches are never asked for it.
    /// </summary>
    private async Task<bool> TryShowDocumentUrlAsync(string url, RenderOptions options, CancellationToken cancellationToken)
    {
        if (!PrivateDocuments.IsDocumentUrl(url))
        {
            return false;
        }

        var page = _documentShelf.Find(url);
        if (page == null)
        {
            _navigationService.SetStatusMessage("That document is no longer open — drop the file again to read it", StatusSeverity.Error);
        }
        else
        {
            ShowDocument(page);
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Refresh on a document: read the file again, keep the reader where it is.</summary>
    private async Task<bool> TryRefreshDocumentAsync(string url, RenderOptions options, CancellationToken cancellationToken)
    {
        if (!PrivateDocuments.IsDocumentUrl(url))
        {
            return false;
        }

        var current = _documentShelf.Find(url);
        if (current?.Document == null || _documentParser == null)
        {
            return true;
        }

        var parser = _documentParser;
        var path = current.Document.SourcePath;
        var result = await Task.Run(() => parser.Parse(path, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (result.Document is { } document)
        {
            var page = BuildDocumentPage(document, path, url);
            _documentShelf.Put(page);
            _navigationService.ReplaceCurrent(page);
            _lineCacheManager.InvalidateLineCache();
            _navigationService.SetStatusMessage("Read the file again", TimeSpan.FromSeconds(3));
        }
        else
        {
            _navigationService.SetStatusMessage(DescribeFailure(result.Failure, current.Document.FileName), StatusSeverity.Error);
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
