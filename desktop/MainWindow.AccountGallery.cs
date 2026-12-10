using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

namespace MinecraftSessionTool;

public partial class MainWindow
{
    private const int AccountsPerPage = 24;
    private List<SavedAccount> filteredAccounts = [];
    private int pageIndex;
    private bool galleryReady;
    private bool updatingMenus;
    private bool compactFiltersOpen;

    private void ToggleGalleryFilters_Click(object sender, RoutedEventArgs e)
    {
        compactFiltersOpen = !compactFiltersOpen;
        GalleryFilterChoices.IsVisible = compactFiltersOpen;
    }

    private void ReloadAccountsList(string? selectId = null)
    {
        bool newAccount = selectId != null && accounts.All(a => a.Id != selectId);
        accounts = CookieStore.LoadAll();
        foreach (var account in accounts) account.Tags ??= [];

        UpdateAccountGallery(newAccount ? selectId : null);
        if (AccountDetailPane.IsVisible)
            SelectAccount(accounts.FirstOrDefault(a => a.Id == currentAccount?.Id));
    }

    private void UpdateAccountGallery(string? revealId = null)
    {
        updatingMenus = true;
        FillFilter(StatusFilterBox, "Mọi trạng thái", accounts.Select(a => a.Status));
        FillFilter(TagFilterBox, "Mọi tag", accounts.SelectMany(a => a.Tags));
        if (SortBox.SelectedIndex < 0) SortBox.SelectedIndex = 0;
        updatingMenus = false;
        galleryReady = true;
        CategoryCookieCount.Text = accounts.Count.ToString();
        RefreshGallery(revealId);
    }

    private static string? FilterValue(ComboBox box) => box.SelectedIndex > 0 ? box.SelectedItem as string : null;

    private static void FillFilter(ComboBox box, string all, IEnumerable<string> values)
    {
        string? selected = FilterValue(box);
        var options = values.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).Prepend(all).ToList();
        if (box.ItemsSource is IEnumerable<string> current && current.SequenceEqual(options)) return;
        box.ItemsSource = options;
        box.SelectedIndex = Math.Max(0, options.FindIndex(1, s => string.Equals(s, selected, StringComparison.OrdinalIgnoreCase)));
    }

    private void RefreshGallery(string? revealId = null)
    {
        string term = SearchBox.Text?.Trim() ?? "";
        string? status = FilterValue(StatusFilterBox);
        string? tag = FilterValue(TagFilterBox);
        int filterCount = (status == null ? 0 : 1) + (tag == null ? 0 : 1);
        GalleryFilterToggle.Content = filterCount == 0 ? "Bộ lọc" : $"Bộ lọc ({filterCount})";
        var matches = accounts.Where(a =>
            (status == null || string.Equals(status, a.Status, StringComparison.OrdinalIgnoreCase)) &&
            (tag == null || a.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) &&
            (term.Length == 0 || a.Username.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                a.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase))));
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        filteredAccounts = (SortBox.SelectedIndex switch
        {
            1 => matches.OrderByDescending(a => a.Username, comparer),
            2 => matches.OrderByDescending(a => a.LastRefreshed).ThenBy(a => a.Username, comparer),
            _ => matches.OrderBy(a => a.Username, comparer)
        }).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
        selectedIds.IntersectWith(filteredAccounts.Select(a => a.Id));
        int pages = Math.Max(1, (filteredAccounts.Count + AccountsPerPage - 1) / AccountsPerPage);
        int revealIndex = revealId == null ? -1 : filteredAccounts.FindIndex(a => a.Id == revealId);
        pageIndex = revealIndex >= 0 ? revealIndex / AccountsPerPage : Math.Clamp(pageIndex, 0, pages - 1);
        updatingMenus = true;
        if (PageBox.ItemCount != pages)
            PageBox.ItemsSource = Enumerable.Range(1, pages).Select(i => $"Trang {i}/{pages}").ToList();
        PageBox.SelectedIndex = pageIndex;
        updatingMenus = false;
        PageNav.IsVisible = pages > 1;
        RenderPage();
    }

    private void RenderPage()
    {
        int start = pageIndex * AccountsPerPage;
        var page = filteredAccounts.Skip(start).Take(AccountsPerPage).ToArray();
        var tiles = AccountsListContainer.Children;
        var visibleAccounts = page.ToHashSet();
        for (int i = tiles.Count - 1; i >= 0; i--)
            if (tiles[i] is AccountTile { Account: { } account } && !visibleAccounts.Contains(account))
                tiles.RemoveAt(i);

        for (int i = 0; i < page.Length; i++)
        {
            var account = page[i];
            var existing = tiles.OfType<AccountTile>().FirstOrDefault(tile => ReferenceEquals(tile.Account, account));
            if (existing != null)
            {
                int index = tiles.IndexOf(existing);
                if (index != i) tiles.Move(index, i);
                continue;
            }
            var (expiry, color, _) = TokenState(account.AccessToken);
            string skinId = string.IsNullOrWhiteSpace(account.Uuid) ? account.Username : account.Uuid;
            var avatar = string.IsNullOrWhiteSpace(skinId) ? Task.FromResult<Bitmap?>(null) : LoadAvatarAsync(skinId, 64);
            var tile = new AccountTile(account, selectedIds.Contains(account.Id), expiry, color, avatar,
                () => OpenAccountDetail(account), value => ToggleAccount(account.Id, value),
                () => ChooseGameFromGallery(account), () => _ = CopyTokenOfAsync(account));
            tile.Tag = account.Id;
            tile.SetActionsAvailable(!busy || importingFiles);
            tiles.Insert(i, tile);
        }

        int end = start + AccountsListContainer.Children.Count;
        int total = filteredAccounts.Count;
        UpdateGalleryColumns(AccountsListContainer.Bounds.Width);
        AccountsToolbar.IsVisible = total > 0;
        GalleryFooter.IsVisible = total > AccountsPerPage;
        ClearAllAccountsButton.IsVisible = total > 0 && total == accounts.Count;
        EmptyAccountsPlaceholder.IsVisible = total == 0;
        bool emptyLibrary = accounts.Count == 0;
        EmptyListTitle.Text = emptyLibrary ? "Chưa có tài khoản" : "Không tìm thấy tài khoản";
        EmptyListHint.Text = emptyLibrary ? "Thêm tài khoản Minecraft đầu tiên vào thư viện." : "Thử tên khác hoặc đặt lại bộ lọc.";
        EmptyListAction.Content = emptyLibrary ? "+  Thêm tài khoản" : "Đặt lại bộ lọc";
        ListCountText.Text = total == accounts.Count ? $"{start + 1}–{end} trong {total} tài khoản" : $"{start + 1}–{end} trong {total} kết quả";
        PreviousPageButton.IsEnabled = pageIndex > 0;
        NextPageButton.IsEnabled = end < total;
        UpdateSelectionUI();
    }

    private void UpdateGalleryColumns(double width)
    {
        int columns = Math.Max(1, (int)(width / 292));
        if (filteredAccounts.Count <= 2) columns = Math.Min(columns, 2);
        AccountsListContainer.Columns = columns;
    }

    private void OpenAccountDetail(SavedAccount account)
    {
        SelectAccount(account);
        AccountDetailPane.Offset = default;
        BackToGalleryButton.Focus();
    }

    private void ChooseGameFromGallery(SavedAccount account)
    {
        if ((busy && !importingFiles) || GameOverlay.IsVisible) return;
        SelectAccount(account);
        returnToGalleryAfterGame = true;
        ConnectGame_Click(this, new RoutedEventArgs());
    }

    private AccountTile? FindTile(string? id) =>
        AccountsListContainer.Children.OfType<AccountTile>().FirstOrDefault(tile => Equals(tile.Tag, id));

    private void BackToGallery_Click(object sender, RoutedEventArgs e)
    {
        string? id = currentAccount?.Id;
        SelectAccount(null);
        var tile = FindTile(id);
        if (tile != null) tile.FocusOpenButton(); else SearchBox.Focus();
    }

    private void ToggleAccount(string id, bool selected)
    {
        if (selected) selectedIds.Add(id); else selectedIds.Remove(id);
        UpdateSelectionUI();
    }

    private void UpdateSelectionUI()
    {
        foreach (var tile in AccountsListContainer.Children.OfType<AccountTile>())
            tile.SetSelected(tile.Tag is string id && selectedIds.Contains(id));
        int count = selectedIds.Count;
        SelectAllCheck.Content = $"Chọn cả {filteredAccounts.Count} tài khoản";
        SelectAllCheck.IsChecked = count == 0 ? false : count == filteredAccounts.Count ? true : null;
        BulkSelectedText.Text = $"Đã chọn {count} tài khoản";
        BulkActionsPanel.IsVisible = count > 0;
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        selectedIds.Clear();
        UpdateSelectionUI();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (selectedIds.Count == filteredAccounts.Count) selectedIds.Clear();
        else selectedIds.UnionWith(filteredAccounts.Select(a => a.Id));
        UpdateSelectionUI();
    }

    private void FiltersChanged()
    {
        if (!galleryReady || updatingMenus) return;
        pageIndex = 0;
        RefreshGallery();
        GalleryScroll.Offset = default;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => FiltersChanged();
    private void GalleryFilter_Changed(object sender, SelectionChangedEventArgs e) => FiltersChanged();

    private void PageBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!galleryReady || updatingMenus || PageBox.SelectedIndex < 0 || PageBox.SelectedIndex == pageIndex) return;
        pageIndex = PageBox.SelectedIndex;
        RenderPage();
        GalleryScroll.Offset = default;
    }

    private void PreviousPage_Click(object sender, RoutedEventArgs e) => PageBox.SelectedIndex--;
    private void NextPage_Click(object sender, RoutedEventArgs e) => PageBox.SelectedIndex++;

    private void EmptyListAction_Click(object sender, RoutedEventArgs e)
    {
        if (accounts.Count == 0) { AddAccount_Click(sender, e); return; }
        updatingMenus = true;
        SearchBox.Clear();
        StatusFilterBox.SelectedIndex = TagFilterBox.SelectedIndex = 0;
        updatingMenus = false;
        FiltersChanged();
        SearchBox.Focus();
    }
}
