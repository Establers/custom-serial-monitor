using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    public string SearchResultCountsText => _activeSearchSnapshot is null
        ? UiText.Get("SearchScope", "Retained logs · manual refresh")
        : UiText.Format("SearchResultCounts", "{0:N0} lines · match {2:N0}/{1:N0} · retained logs",
            SearchResultMatchedLineCount, SearchMatchCount, CurrentSearchMatchIndex);

    public string SearchResultPageText => SearchResultPageCount == 0
        ? string.Empty
        : UiText.Format("SearchResultPage", "Page {0:N0}/{1:N0}",
            SearchResultPageNumber, SearchResultPageCount);

    public bool HasSearchRows => SearchResults.Count != 0;
    public bool ShowSearchPrompt => !HasSearchRows && !_isSearchRunning;
    public bool ShowSearchProgress => _isSearchRunning;
    public bool CanBrowseSearchPages => CanNavigateSearchSnapshot();
    public bool HasMultipleSearchPages => SearchResultPageCount > 1;
    public string SearchQueryLabel => _activeSearchSnapshot is { } search
        ? search.SearchText.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t")
        : UiText.Get("SearchPanelFind", "Find in log");

    public string SearchHitPosition => UiText.Format("SearchPanelPosition", "{0:N0} / {1:N0} matches",
        CurrentSearchMatchIndex, SearchMatchCount);

    public string SearchPageRange => HasMultipleSearchPages
        ? UiText.Format("SearchPanelRange", "{0:N0}–{1:N0} of {2:N0} lines",
            _searchResultPageIndex * SearchResultPageSize + 1,
            _searchResultPageIndex * SearchResultPageSize + SearchResults.Count, SearchResultMatchedLineCount)
        : UiText.Format("SearchPanelLines", "{0:N0} lines", SearchResultMatchedLineCount);

    public string SearchPageLabel => $"{SearchResultPageNumber} / {SearchResultPageCount}";
    public bool OnNewestSearchPage => HasMultipleSearchPages && SearchResultPageNumber == SearchResultPageCount;
    public string NextSearchPageGlyph => SearchResultPageNumber < SearchResultPageCount ? "\uE76C" : "\uE72C";
    public string NextSearchPageHint => SearchResultPageNumber < SearchResultPageCount
        ? UiText.Get("SearchPanelNext", "Next page")
        : UiText.Get("SearchPanelLatest", "Refresh and show the newest page");

    public string SearchPanelNotice => !HasSearchRows || _isSearchRunning ? string.Empty
        : !string.IsNullOrEmpty(_lastSearchError) || !string.IsNullOrEmpty(_lastSearchResultBuildError)
            ? UiText.Get("SearchPanelError", "Failed")
        : _areSearchCriteriaStale ? UiText.Get("SearchPanelEdited", "Query changed")
        : AreSearchResultsStale ? UiText.Get("SearchPanelStale", "Log changed")
        : string.Empty;

    internal Task JumpToSearchHitAsync(long number)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0 || !CanNavigateSearchSnapshot() ||
            number < 1 || number > SearchMatchCount) return Task.CompletedTask;
        return NavigateSearchSnapshotAsync(0, Interlocked.Read(ref _searchGeneration),
            _searchShortcutCancellation.Token, number - 1);
    }

    internal async Task<bool> BrowseSearchPageAsync(int pageNumber)
    {
        if (!CanBrowseSearchPages || _activeSearchSnapshot is not { } snapshot ||
            pageNumber < 1 || pageNumber > SearchResultPageCount) return false;
        if (SearchResultPageNumber == pageNumber)
        {
            // Staying here is an explicit request too. Retire a pending F3 or page change.
            Interlocked.Increment(ref _searchNavigationRevision);
            CancelActiveSearchResultBuild();
            return true;
        }
        return await UpdateSearchResultsPageAsync(snapshot, pageNumber - 1, Interlocked.Read(ref _searchGeneration));
    }

    private void NotifySearchPanelChanged()
    {
        OnPropertyChanged(nameof(HasSearchRows));
        OnPropertyChanged(nameof(HasMultipleSearchPages));
        OnPropertyChanged(nameof(SearchHitPosition));
        OnPropertyChanged(nameof(SearchQueryLabel));
        OnPropertyChanged(nameof(SearchPageRange));
        OnPropertyChanged(nameof(SearchPageLabel));
        OnPropertyChanged(nameof(OnNewestSearchPage));
        OnPropertyChanged(nameof(NextSearchPageGlyph));
        OnPropertyChanged(nameof(NextSearchPageHint));
        NotifySearchPanelState();
    }

    private void NotifySearchPanelState()
    {
        OnPropertyChanged(nameof(ShowSearchPrompt));
        OnPropertyChanged(nameof(ShowSearchProgress));
        OnPropertyChanged(nameof(SearchPanelNotice));
        OnPropertyChanged(nameof(CanBrowseSearchPages));
    }

    private void UpdateSearchResultStatus()
    {
        var status = GetSearchResultStatus();
        if (SearchResultStatusText == status) return;
        SearchResultStatusText = status;
        NotifySearchPanelState();
    }

    private string GetSearchResultStatus()
    {
        if (_isSearchRunning) return UiText.Get("SearchStateRunning", "Searching…");
        if (!string.IsNullOrWhiteSpace(_lastSearchError))
            return UiText.Format("SearchStateFailed", "Search failed — {0}",
                FailureDetail(_lastSearchError, "Search failed: "));
        if (!string.IsNullOrWhiteSpace(_lastSearchResultBuildError))
            return UiText.Format("SearchPageStateFailed", "Could not display results — {0}",
                FailureDetail(_lastSearchResultBuildError, "Search result build failed: "));
        if (_activeSearchSnapshot is null && SearchResults.Count == 0)
            return UiText.Get("SearchStateInitial", "Enter search text, then search.");
        if (_areSearchCriteriaStale)
            return UiText.Get("SearchStateCriteriaChanged", "Conditions changed — search again or Refresh.");
        if (AreSearchResultsStale)
            return UiText.Get("SearchStateLogsChanged", "Logs changed — Refresh to include the latest logs.");
        return SearchMatchCount == 0
            ? UiText.Get("SearchStateNoMatches", "No matches. Change the search conditions.")
            : UiText.Get("SearchStateCurrent", "Manual refresh · Enter on a result opens its source log.");
    }

    private static string FailureDetail(string diagnostic, string prefix) =>
        diagnostic.StartsWith(prefix, StringComparison.Ordinal) ? diagnostic[prefix.Length..] : diagnostic;

    private void ClearSearchResultBuildError()
    {
        if (string.IsNullOrEmpty(_lastSearchResultBuildError)) return;
        _lastSearchResultBuildError = string.Empty;
        OnPropertyChanged(nameof(LastSearchResultBuildError));
    }
}
