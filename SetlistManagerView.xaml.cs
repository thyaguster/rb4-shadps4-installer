using System.ComponentModel;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Controls;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

namespace RB4ShadPS4Installer;

public partial class SetlistManagerView : UserControl
{
    private InstalledSongInfo[] _incomingSongs = [];
    private readonly InstalledGame _game;
    private readonly string _user, _addons;
    private IReadOnlyList<SetlistSong> _songs = [];
    private readonly List<SetlistSong> _ordered = [];
    private IReadOnlyList<SongChoice> _choices = [];
    private SongPress? _songPress;
    private DropMarker? _dropMarker;
    private long _lastDragScroll;
    private bool _dropAttempted;
    private const string SongDragFormat = "RB4.SetlistSong.v1";
    private sealed record SongPress(ListBox Source, int Index, SetlistSong Song, Point Position, ModifierKeys Modifiers);
    internal sealed record SongDragPayload(SetlistManagerView Owner, bool FromOrder, int SourceIndex, SetlistSong Song);
    internal sealed class SongChoice(SetlistSong song, bool included) : INotifyPropertyChanged
    {
        public SetlistSong Song { get; } = song;
        public string Name => Song.Name;
        public string Artist => Song.Artist;
        public bool Included { get; private set; } = included;
        public string Glyph => Included ? "✓" : "+";
        public string ActionHint => Included ? "Click to remove from this setlist" : "Click to add to this setlist";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetIncluded(bool value)
        {
            if (Included == value) return; Included = value;
            foreach (var name in new[] { nameof(Included), nameof(Glyph), nameof(ActionHint) }) PropertyChanged?.Invoke(this, new(name));
        }
    }
    private SetlistSnapshot? _snapshot;
    private NativeSetlist? _editing;
    private string? _openedPlayer, _undo;
    private bool _busy, _loadingSelection, _saving;
    private readonly Func<string, bool>? _confirmDiscard;
    private readonly Func<NativeSetlist, bool>? _confirmDelete;
    internal SetlistManagerView(InstalledGame game, string user, string? addons = null, Func<string, bool>? confirmDiscard = null, Func<NativeSetlist, bool>? confirmDelete = null, IReadOnlyList<InstalledSongInfo>? incomingSongs = null)
    { _game = game; _user = user; _addons = addons ?? ShadPs4Locator.FindAddonDirectory(user); _confirmDiscard = confirmDiscard; _confirmDelete = confirmDelete; _incomingSongs = incomingSongs?.ToArray() ?? []; InitializeComponent();
        LibrarySelectionBanner.Visibility = _incomingSongs.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        LibrarySelectionText.Text = $"{_incomingSongs.Length} songs from your library. Choose a saved setlist, or create one.";
    }
    internal bool HasUnsavedChanges => NameText is not null &&
        (!string.Equals(NameText.Text, _editing?.Name ?? string.Empty, StringComparison.Ordinal) ||
         (ShuffleCheck?.IsChecked == true) != (_editing?.Shuffle ?? false) ||
         !_ordered.Select(s => s.Id).SequenceEqual(_editing?.SongIds ?? []));
    private void NameEdited(object sender, TextChangedEventArgs e) => UpdateDirtyUi();
    private void ShuffleEdited(object sender, RoutedEventArgs e) => UpdateDirtyUi();
    private void UpdateDirtyUi()
    {
        if (UnsavedBadge is null) return;
        UnsavedBadge.Visibility = HasUnsavedChanges ? Visibility.Visible : Visibility.Collapsed;
        
        if (ExportFileButton is not null) ExportFileButton.IsEnabled = _ordered.Count > 0 && !string.IsNullOrWhiteSpace(NameText.Text);
    }
    private bool ConfirmDiscard(string action)
    {
        if (!HasUnsavedChanges) return true;
        bool discard;
        if (_confirmDiscard is not null) discard = _confirmDiscard(action);
        else
        {
            var dialog = new ConfirmationWindow("Unsaved setlist changes", "Keep your setlist edits?",
                $"This setlist has changes that have not been saved to RB4. Keep editing to save them, or discard them to {action}.", "Discard changes") { Owner = Window.GetWindow(this) };
            ((Button)dialog.FindName("ConfirmButton")).IsDefault = false;
            var keepEditing = (Button)dialog.FindName("CancelButton"); keepEditing.Content = "Keep editing"; keepEditing.IsDefault = true;
            discard = dialog.ShowDialog() == true;
        }
        if (!discard) StatusText.Text = "Your unsaved edits are still here.";
        return discard;
    }
    internal bool TryClose()
    {
        if (_busy || _saving || !ConfirmDiscard("close the setlist editor")) return false;
        ClearDropFeedback();
        return true;
    }
    private async void WindowLoaded(object sender, RoutedEventArgs e) => await RefreshAll();
    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (!_busy && ConfirmDiscard("refresh the library")) await RefreshAll(discardDraft: true);
    }
    private async Task RefreshAll(bool discardDraft = false)
    {
        if (_busy) return; _busy = true; IsEnabled = false;
        try
        {
            var player = PlayerCombo.SelectedItem as string;
            var songs = await Task.Run(() => SetlistSongCatalog.Load(_game, _addons, default));
            PlayerCombo.ItemsSource = NativeSetlistService.Players(_user, _game.TitleId);
            PlayerCombo.SelectedItem = player;
            if (PlayerCombo.SelectedIndex < 0 && PlayerCombo.Items.Count > 0) PlayerCombo.SelectedIndex = 0;
            _songs = songs;
            CollectionCombo.ItemsSource = new[] { "All songs" }.Concat(_songs.SelectMany(s => s.Collections).Distinct(StringComparer.CurrentCultureIgnoreCase).Order()).ToArray();
            CollectionCombo.SelectedIndex = 0; ApplyFilter(); ReadPlayer();
            if (discardDraft && _editing is null) ResetEditor();
            StatusText.Text = _snapshot is null ? "No player save found. Join RB4 once, save, then refresh."
                : $"{_snapshot.Document.Setlists.Length} saved setlists · {songs.Count} available songs";
        }
        catch (Exception ex) { ClearSaved(); StatusText.Text = ex.Message; }
        finally { _busy = false; IsEnabled = true; }
    }
    private void ClearSaved()
    {
        _snapshot = null; ExportButton.IsEnabled = false;
        DuplicateButton.IsEnabled = DeleteSetlistButton.IsEnabled = false;
        _loadingSelection = true;
        try { ExistingList.ItemsSource = null; }
        finally { _loadingSelection = false; }
        SavedCountText.Text = "No save loaded"; NoSavedText.Visibility = Visibility.Visible;
    }
    private void ReadPlayer()
    {
        ClearSaved();
        if (PlayerCombo.SelectedItem is not string player) { ResetEditor(); return; }
        var snapshot = NativeSetlistService.Read(_user, _game.TitleId, player);
        _snapshot = snapshot;
        PlayerCombo.ToolTip = snapshot.Path;
        var changedPlayer = _openedPlayer != player;
        _openedPlayer = player;
        _loadingSelection = true;
        try
        {
            ExistingList.ItemsSource = snapshot.Document.Setlists;
            ExistingList.SelectedItem = changedPlayer ? snapshot.Document.Setlists.FirstOrDefault()
                : snapshot.Document.Setlists.FirstOrDefault(s => _editing is not null && s.Identity.SequenceEqual(_editing.Identity));
        }
        finally { _loadingSelection = false; }
        SavedCountText.Text = $"{snapshot.Document.Setlists.Length} / 32 setlists";
        NoSavedText.Visibility = snapshot.Document.Setlists.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ExistingList.SelectedItem is NativeSetlist saved) OpenSetlist(saved);
        else if (changedPlayer || _editing is not null) ResetEditor();
        UpdateExportButton();
    }
    private void PlayerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _busy || _loadingSelection) return;
        if (!ConfirmDiscard("switch players"))
        {
            _loadingSelection = true;
            try { PlayerCombo.SelectedItem = e.RemovedItems.OfType<string>().FirstOrDefault(); }
            finally { _loadingSelection = false; }
            return;
        }
        _undo = null; UndoButton.IsEnabled = false;
        try { ReadPlayer(); StatusText.Text = "Saved setlists for local player " + PlayerCombo.SelectedItem; }
        catch (Exception ex) { ClearSaved(); ResetEditor(); StatusText.Text = ex.Message; }
    }
    private void SavedSetlistChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSelection || ExistingList.SelectedItem is not NativeSetlist saved) return;
        if (_editing is not null && saved.Identity.SequenceEqual(_editing.Identity)) return;
        if (!ConfirmDiscard("open another setlist"))
        {
            _loadingSelection = true;
            try { ExistingList.SelectedItem = e.RemovedItems.OfType<NativeSetlist>().FirstOrDefault(); }
            finally { _loadingSelection = false; }
            return;
        }
        OpenSetlist(saved);
    }
    private void OpenSetlist(NativeSetlist saved)
    {
        _editing = saved; NameText.Text = saved.Name; ShuffleCheck.IsChecked = saved.Shuffle;
        _ordered.Clear();
        foreach (var id in saved.SongIds)
            _ordered.Add(_songs.FirstOrDefault(s => s.Id == id) ?? new(id, $"Unavailable song #{id}", "Enable its add-on to resolve this song", 0, [], "Unavailable"));
        EditorHeading.Text = "Edit saved setlist"; RefreshOrder(); UpdateExportButton();
        StatusText.Text = $"Loaded “{saved.Name}” from the game's save.";
    }
    private void ResetEditor()
    {
        _editing = null; _ordered.Clear(); NameText.Text = string.Empty; ShuffleCheck.IsChecked = false;
        EditorHeading.Text = "New setlist"; RefreshOrder(); UpdateExportButton();
    }
    private void AddLibrarySongs(object sender, RoutedEventArgs e) => AddIncomingSongs(false);
    private void NewWithLibrarySongs(object sender, RoutedEventArgs e) => AddIncomingSongs(true);
    internal bool AddIncomingSongs(bool newSetlist)
    {
        if (_busy || _saving || _incomingSongs.Length == 0) return false;
        if (_snapshot is null) { StatusText.Text = "No player save loaded. Join RB4 once, save, then refresh before creating a setlist."; return false; }
        try
        {
            var resolved = LibrarySetlistSelectionService.Resolve(_incomingSongs, _songs);
            var added = resolved.Where(s => newSetlist || _ordered.All(o => o.Id != s.Id)).ToArray();
            if ((newSetlist ? 0 : _ordered.Count) + added.Length > 100)
                throw new InvalidOperationException("A setlist can contain up to 100 songs. Remove some songs or choose a new setlist.");
            if (newSetlist)
            {
                if (!ConfirmDiscard("create a setlist from the selected library songs")) return false;
                _loadingSelection = true;
                try { ExistingList.SelectedItem = null; } finally { _loadingSelection = false; }
                ResetEditor();
            }
            Add(added);
            _incomingSongs = []; LibrarySelectionBanner.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Added {added.Length} songs to the draft. " + (newSetlist ? "Name it and choose Create in game." : (_editing is null ? "Name it and choose Create in game." : "Choose Save changes to update RB4."));
            if (newSetlist) NameText.Focus();
            return true;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; return false; }
    }

    private void NewSetlistClicked(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard("start a new setlist")) return;
        _loadingSelection = true;
        try { ExistingList.SelectedItem = null; }
        finally { _loadingSelection = false; }
        ResetEditor(); NameText.Focus(); StatusText.Text = "Name your setlist and add songs from the middle column.";
    }
    private void DuplicateSetlistClicked(object sender, RoutedEventArgs e) => DuplicateCurrentSetlist();
    internal bool DuplicateCurrentSetlist()
    {
        if (_snapshot is null || _editing is null) return false;
        var name = SetlistTransferService.UniqueName(string.IsNullOrWhiteSpace(NameText.Text) ? _editing.Name : NameText.Text,
            _snapshot.Document.Setlists.Select(s => s.Name), copy: true);
        _loadingSelection = true;
        try { ExistingList.SelectedItem = null; }
        finally { _loadingSelection = false; }
        // Carry the current draft edits into the copy; the original saved identity is untouched.
        _editing = null; NameText.Text = name; EditorHeading.Text = "Duplicate setlist"; UpdateExportButton();
        StatusText.Text = "Copy ready as a draft. Choose Create in game to save it."; return true;
    }
    private async void DeleteSetlistClicked(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || _editing is null || PlayerCombo.SelectedItem is not string player) return;
        var target = _editing; bool confirmed;
        if (_confirmDelete is not null) confirmed = _confirmDelete(target);
        else
        {
            var dialog = new ConfirmationWindow("Delete saved setlist", $"Delete “{target.Name}” from RB4?",
                "This removes the playlist for player " + player + ". Songs stay installed. A backup is created so you can undo the deletion." +
                (HasUnsavedChanges ? " Unsaved edits to this playlist will also be discarded." : ""), "Delete setlist") { Owner = Window.GetWindow(this) };
            ((Button)dialog.FindName("ConfirmButton")).IsDefault = false;
            ((Button)dialog.FindName("CancelButton")).IsDefault = true;
            confirmed = dialog.ShowDialog() == true;
        }
        if (!confirmed) return;
        var snapshot = _snapshot; _saving = true; IsEnabled = false;
        try
        {
            _undo = await Task.Run(() => NativeSetlistService.Delete(_user, _game.TitleId, player, snapshot, target.Identity));
            _editing = null; _openedPlayer = null; ReadPlayer(); UndoButton.IsEnabled = true;
            UndoButton.ToolTip = "Restore the deleted setlist. Backup: " + Path.GetDirectoryName(_undo);
            StatusText.Text = $"Deleted “{target.Name}”. Songs remain installed; Undo save restores the preceding profile.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _saving = false; IsEnabled = true; UpdateDirtyUi(); }
    }
    private void ImportSetlistClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Import an RB4 playlist", Filter = "RB4 playlist (*.rb4setlist)|*.rb4setlist|JSON (*.json)|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try { ImportPlaylist(dialog.FileName); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    internal bool ImportPlaylist(string path)
    {
        // Read/validate before asking to discard: a bad file must not erase the existing draft.
        var imported = SetlistTransferService.Resolve(SetlistTransferService.Read(path), _songs);
        if (!ConfirmDiscard("import a playlist")) return false;
        var name = SetlistTransferService.UniqueName(imported.Name, _snapshot?.Document.Setlists.Select(s => s.Name) ?? [], copy: false);
        _loadingSelection = true;
        try { ExistingList.SelectedItem = null; }
        finally { _loadingSelection = false; }
        _editing = null; _ordered.Clear(); _ordered.AddRange(imported.Songs); NameText.Text = name; ShuffleCheck.IsChecked = imported.Shuffle;
        EditorHeading.Text = "Imported setlist"; RefreshOrder(); UpdateExportButton();
        StatusText.Text = imported.MissingCount == 0 ? $"Imported “{name}” as a draft. Save it to add it to RB4."
            : $"Imported “{name}”: {imported.MissingCount} unavailable or ambiguous song(s). Enable/import those songs or remove them before saving.";
        return true;
    }
    private void ExportSetlistClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var value = SetlistTransferService.Create(NameText.Text, ShuffleCheck.IsChecked == true, _ordered);
            var name = new string(value.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
            var dialog = new SaveFileDialog { Title = "Export an RB4 playlist", FileName = (name.Length > 0 ? name : "playlist") + ".rb4setlist",
                DefaultExt = ".rb4setlist", Filter = "RB4 playlist (*.rb4setlist)|*.rb4setlist|JSON (*.json)|*.json", OverwritePrompt = true };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            SetlistTransferService.Write(dialog.FileName, value);
            StatusText.Text = "Playlist exported. It contains song references; the recipient needs the songs installed.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void UpdateExportButton()
    {
        ExportButton.Content = _editing is null ? "Create in game" : "Save changes";
        ExportButton.IsEnabled = _snapshot is not null && (_editing is not null || _snapshot.Document.Setlists.Length < 32);
        DuplicateButton.IsEnabled = DeleteSetlistButton.IsEnabled = _snapshot is not null && _editing is not null;
        UpdateDirtyUi();
    }
    private void FilterChanged(object sender, SelectionChangedEventArgs e) { if (IsInitialized) ApplyFilter(); }
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (IsInitialized) ApplyFilter(); }
    private void ApplyFilter()
    {
        if (SongsList is null || SearchText is null) return;
        if (SearchHint is not null) SearchHint.Visibility = string.IsNullOrEmpty(SearchText.Text) ? Visibility.Visible : Visibility.Collapsed;
        var collection = CollectionCombo.SelectedIndex > 0 ? CollectionCombo.SelectedItem as string : null;
        _choices = _songs.Where(s => (collection is null || s.Collections.Contains(collection, StringComparer.CurrentCultureIgnoreCase)) &&
            s.Display.Contains(SearchText.Text.Trim(), StringComparison.CurrentCultureIgnoreCase))
            .Select(s => new SongChoice(s, _ordered.Any(o => o.Id == s.Id))).ToArray();
        SongsList.ItemsSource = _choices;
    }
    private void Add(IEnumerable<SetlistSong> songs)
    {
        var added = songs.Where(s => _ordered.All(o => o.Id != s.Id)).ToArray();
        if (_ordered.Count + added.Length > 100) { StatusText.Text = "A setlist can contain up to 100 songs. Select fewer songs."; return; }
        _ordered.AddRange(added); RefreshOrder();
        if (string.IsNullOrWhiteSpace(NameText.Text) && CollectionCombo.SelectedIndex > 0)
        {
            var collection = CollectionCombo.SelectedItem as string ?? "";
            NameText.Text = collection[..Math.Min(32, collection.Length)];
        }
    }
    private void AddSelected(object sender, RoutedEventArgs e) => Add(SongsList.SelectedItems.Cast<SongChoice>().Select(c => c.Song));
    private void AddFiltered(object sender, RoutedEventArgs e) => Add(_choices.Select(c => c.Song));
    private void RefreshOrder()
    {
        OrderList.ItemsSource = _ordered.ToArray();
        foreach (var choice in _choices) choice.SetIncluded(_ordered.Any(s => s.Id == choice.Song.Id));
        var missing = _ordered.Count(s => s.DurationMs <= 0);
        var duration = missing > 0 && _editing is not null ? _editing.DurationMs : _ordered.Sum(s => s.DurationMs);
        CountText.Text = $"{_ordered.Count} / 100 songs · {TimeSpan.FromMilliseconds(duration):hh\\:mm\\:ss}" + (missing > 0 ? $" · {missing} unavailable" : "");
        UpdateDirtyUi();
    }
    private void Move(int delta)
    {
        var at = OrderList.SelectedIndex; var next = at + delta;
        if (at < 0 || next < 0 || next >= _ordered.Count) return;
        (_ordered[at], _ordered[next]) = (_ordered[next], _ordered[at]); RefreshOrder(); OrderList.SelectedIndex = next;
    }
    private void MoveUp(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown(object sender, RoutedEventArgs e) => Move(1);
    private void RemoveSong(object sender, RoutedEventArgs e) { if (OrderList.SelectedIndex is var i && i >= 0) { _ordered.RemoveAt(i); RefreshOrder(); } }
    private static ListBoxItem? SongContainer(ListBox list, DependencyObject? source) =>
        source is null ? null : ItemsControl.ContainerFromElement(list, source) as ListBoxItem;
    private static SetlistSong? SongAt(ListBox list, int index) => index < 0 || index >= list.Items.Count ? null : list.Items[index] switch
    { SongChoice choice => choice.Song, SetlistSong song => song, _ => null };
    private void SongPointerDown(object sender, MouseButtonEventArgs e)
    {
        _songPress = null;
        if (e.ClickCount != 1 || sender is not ListBox list || SongContainer(list, e.OriginalSource as DependencyObject) is not { } row) return;
        var index = list.ItemContainerGenerator.IndexFromContainer(row);
        if (SongAt(list, index) is { } song) _songPress = new(list, index, song, e.GetPosition(list), Keyboard.Modifiers);
    }
    private void SongPointerUp(object sender, MouseButtonEventArgs e)
    {
        var press = _songPress; _songPress = null;
        if (press is null || sender is not ListBox list || list != press.Source ||
            SongContainer(list, e.OriginalSource as DependencyObject) is not { } row ||
            list.ItemContainerGenerator.IndexFromContainer(row) != press.Index || SongAt(list, press.Index)?.Id != press.Song.Id) return;
        var at = e.GetPosition(list);
        if (Math.Abs(at.X - press.Position.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(at.Y - press.Position.Y) >= SystemParameters.MinimumVerticalDragDistance) return;
        ActivateSongAt(list, press.Index, press.Modifiers | Keyboard.Modifiers);
    }
    internal void ActivateSongAt(ListBox list, int index, ModifierKeys modifiers)
    {
        // Modified clicks retain normal extended selection for the bulk action buttons.
        if (modifiers != ModifierKeys.None || SongAt(list, index) is not { } song) return;
        if (list == OrderList)
        {
            _ordered.RemoveAt(index); RefreshOrder(); OrderList.SelectedIndex = Math.Min(index, _ordered.Count - 1);
            StatusText.Text = $"Removed “{song.Name}” from the draft.";
        }
        else if (list == SongsList)
        {
            if (_ordered.RemoveAll(s => s.Id == song.Id) > 0)
            { RefreshOrder(); StatusText.Text = $"Removed “{song.Name}” from the draft."; }
            else
            {
                var previous = _ordered.Count; Add([song]);
                if (_ordered.Count > previous) { OrderList.SelectedIndex = _ordered.Count - 1; StatusText.Text = $"Added “{song.Name}” to the draft."; }
            }
        }
    }
    private void SongPointerMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _songPress = null; return; }
        var press = _songPress;
        if (press is null || sender is not ListBox list || list != press.Source) return;
        var at = e.GetPosition(list);
        if (Math.Abs(at.X - press.Position.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(at.Y - press.Position.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        // Clear the pending click before entering WPF's nested drag loop. An aborted drag
        // must never fall through into click-to-remove on mouse release.
        _songPress = null;
        if (SongAt(list, press.Index)?.Id != press.Song.Id) return;
        var payload = new SongDragPayload(this, list == OrderList, press.Index, press.Song);
        _dropAttempted = false;
        try
        {
            var result = DragDrop.DoDragDrop(list, new DataObject(SongDragFormat, payload), DragDropEffects.Copy | DragDropEffects.Move);
            if (result == DragDropEffects.None && !_dropAttempted) StatusText.Text = "Drag cancelled. The draft was not changed.";
        }
        finally { ClearDropFeedback(); }
        e.Handled = true;
    }
    private bool ValidDrag(SongDragPayload payload) => ReferenceEquals(payload.Owner, this) &&
        (payload.FromOrder ? payload.SourceIndex >= 0 && payload.SourceIndex < _ordered.Count && _ordered[payload.SourceIndex].Id == payload.Song.Id
            : _songs.Any(s => s.Id == payload.Song.Id));
    private SongDragPayload? ReadDrag(IDataObject data) => data.GetDataPresent(SongDragFormat, false) &&
        data.GetData(SongDragFormat, false) is SongDragPayload payload && ValidDrag(payload) ? payload : null;
    private int DropSlot(Point position)
    {
        var lastVisible = -1;
        for (var index = 0; index < OrderList.Items.Count; index++)
        {
            if (OrderList.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem row) continue;
            var bounds = row.TransformToAncestor(OrderList).TransformBounds(new Rect(row.RenderSize));
            if (bounds.Bottom < 0) continue;
            if (bounds.Top > OrderList.ActualHeight) break;
            lastVisible = index;
            if (position.Y < bounds.Top + bounds.Height / 2) return index;
            if (position.Y <= bounds.Bottom) return index + 1;
        }
        return lastVisible >= 0 ? lastVisible + 1 : _ordered.Count;
    }
    private void SongDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true; e.Effects = DragDropEffects.None;
        if (sender is not ListBox list || ReadDrag(e.Data) is not { } payload || (list == SongsList && !payload.FromOrder))
        { ClearDropFeedback(); return; }
        e.Effects = payload.FromOrder || _ordered.Any(s => s.Id == payload.Song.Id) ? DragDropEffects.Move : DragDropEffects.Copy;
        if (list == OrderList)
        {
            AutoScrollOrder(e.GetPosition(OrderList));
            ShowDropMarker(DropSlot(e.GetPosition(OrderList)));
        }
        else
        {
            ClearDropFeedback(); SongsList.BorderBrush = new SolidColorBrush(Color.FromRgb(230, 184, 92));
            StatusText.Text = "Drop here to remove this song from the draft.";
        }
    }
    private void AutoScrollOrder(Point point)
    {
        if (Environment.TickCount64 - _lastDragScroll < 80 || point.Y >= 24 && point.Y <= OrderList.ActualHeight - 24) return;
        ScrollViewer? FindScroll(DependencyObject parent)
        {
            if (parent is ScrollViewer scroll) return scroll;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindScroll(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
            return null;
        }
        if (FindScroll(OrderList) is not { } viewer) return;
        if (point.Y < 24) viewer.LineUp(); else viewer.LineDown();
        _lastDragScroll = Environment.TickCount64; OrderList.UpdateLayout();
    }
    private void ShowDropMarker(int slot)
    {
        SongsList.ClearValue(BorderBrushProperty);
        if (AdornerLayer.GetAdornerLayer(OrderList) is not { } layer) return;
        if (_dropMarker is null) { _dropMarker = new(OrderList); layer.Add(_dropMarker); }
        double y = slot == 0 ? 6 : Math.Max(6, OrderList.ActualHeight - 6);
        if (slot < OrderList.Items.Count && OrderList.ItemContainerGenerator.ContainerFromIndex(slot) is ListBoxItem row)
            y = row.TransformToAncestor(OrderList).Transform(new Point()).Y;
        else if (OrderList.Items.Count > 0 && OrderList.ItemContainerGenerator.ContainerFromIndex(OrderList.Items.Count - 1) is ListBoxItem last)
            y = last.TransformToAncestor(OrderList).Transform(new Point(0, last.ActualHeight)).Y;
        _dropMarker.LineY = Math.Clamp(y, 3, Math.Max(3, OrderList.ActualHeight - 3)); _dropMarker.InvalidateVisual();
    }
    private void ClearDropFeedback()
    {
        if (_dropMarker is not null) { AdornerLayer.GetAdornerLayer(OrderList)?.Remove(_dropMarker); _dropMarker = null; }
        SongsList.ClearValue(BorderBrushProperty);
    }
    private void SongDragLeave(object sender, DragEventArgs e) => ClearDropFeedback();
    private void SongDrop(object sender, DragEventArgs e)
    {
        _songPress = null; e.Handled = true; e.Effects = DragDropEffects.None;
        try
        {
            if (sender is not ListBox list || ReadDrag(e.Data) is not { } payload) return;
            _dropAttempted = true;
            var slot = list == OrderList ? DropSlot(e.GetPosition(OrderList)) : 0;
            if (ApplySongDrop(payload, list, slot)) e.Effects = payload.FromOrder ? DragDropEffects.Move : DragDropEffects.Copy;
        }
        finally { ClearDropFeedback(); }
    }
    internal bool ApplySongDrop(SongDragPayload payload, ListBox target, int slot)
    {
        if (!ValidDrag(payload) || target != OrderList && target != SongsList) return false;
        if (target == SongsList)
        {
            if (!payload.FromOrder) return false;
            _ordered.RemoveAt(payload.SourceIndex); RefreshOrder();
            StatusText.Text = $"Removed “{payload.Song.Name}” from the draft."; return true;
        }
        slot = Math.Clamp(slot, 0, _ordered.Count);
        var sourceIndex = payload.FromOrder ? payload.SourceIndex : _ordered.FindIndex(s => s.Id == payload.Song.Id);
        if (sourceIndex < 0 && _ordered.Count >= 100)
        { StatusText.Text = "A setlist can contain up to 100 songs."; return false; }
        if (sourceIndex >= 0) { _ordered.RemoveAt(sourceIndex); if (sourceIndex < slot) slot--; }
        _ordered.Insert(slot, payload.Song); RefreshOrder(); OrderList.SelectedIndex = slot;
        if (OrderList.SelectedItem is { } selected) OrderList.ScrollIntoView(selected);
        StatusText.Text = $"{(sourceIndex >= 0 ? "Moved" : "Added")} “{payload.Song.Name}” in the draft."; return true;
    }
    private sealed class DropMarker : Adorner
    {
        public DropMarker(UIElement owner) : base(owner) { IsHitTestVisible = false; }
        public double LineY { get; set; }
        protected override void OnRender(DrawingContext drawingContext)
        {
            var brush = new SolidColorBrush(Color.FromRgb(230, 184, 92));
            drawingContext.DrawLine(new Pen(brush, 2), new Point(5, LineY), new Point(Math.Max(5, AdornedElement.RenderSize.Width - 5), LineY));
        }
    }
    internal (NativeSetlist Edited, NativeSetlist[] All) PrepareExport()
    {
        if (_snapshot is null) throw new InvalidOperationException("Select a player save first.");
        var ids = _ordered.Select(s => s.Id).ToArray();
        if (_ordered.Any(s => s.DurationMs <= 0) && (_editing is null || !ids.SequenceEqual(_editing.SongIds)))
            throw new InvalidOperationException("Some songs are unavailable. Enable their add-ons or remove them before saving.");
        var duration = _editing is not null && ids.SequenceEqual(_editing.SongIds) ? _editing.DurationMs : _ordered.Sum(s => s.DurationMs);
        var list = new NativeSetlist(NameText.Text.Trim(), duration, ids, ShuffleCheck.IsChecked == true, _editing?.Identity.ToArray() ?? Guid.NewGuid().ToByteArray());
        NativeSetlistCodec.Validate(list);
        if (_snapshot.Document.Setlists.Any(s => !s.Identity.SequenceEqual(list.Identity) && s.Name.Equals(list.Name, StringComparison.CurrentCultureIgnoreCase)))
            throw new InvalidOperationException("That player already has a setlist with this name. Choose a different name.");
        if (_editing is null) return (list, _snapshot.Document.Setlists.Append(list).ToArray());
        if (!_snapshot.Document.Setlists.Any(s => s.Identity.SequenceEqual(_editing.Identity))) throw new InvalidOperationException("This setlist changed. Refresh before saving.");
        return (list, _snapshot.Document.Setlists.Select(s => s.Identity.SequenceEqual(list.Identity) ? list : s).ToArray());
    }
    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || PlayerCombo.SelectedItem is not string player) return;
        try
        {
            var (list, all) = PrepareExport();
            var action = _editing is null ? "Create" : "Update";
            var confirm = new ConfirmationWindow("Save in-game setlist", $"{action} “{list.Name}” for player {player}?",
                $"{list.SongIds.Length} songs. The player save is backed up first. Find this setlist in Quickplay → Setlists on the next launch.", "Save to game") { Owner = Window.GetWindow(this) };
            if (confirm.ShowDialog() != true) return;
            IsEnabled = false; _saving = true;
            var snapshot = _snapshot;
            _undo = await Task.Run(() => NativeSetlistService.Write(_user, _game.TitleId, player, snapshot, all));
            _editing = list; ReadPlayer(); UndoButton.IsEnabled = true;
            StatusText.Text = $"Saved “{list.Name}” to RB4 for player {player}.";
            UndoButton.ToolTip = "Restore the preceding save. Backup: " + Path.GetDirectoryName(_undo);
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _saving = false; IsEnabled = true; UpdateDirtyUi(); }
    }
    private void UndoClicked(object sender, RoutedEventArgs e)
    {
        if (_undo is null || PlayerCombo.SelectedItem is not string player) return;
        if (!ConfirmDiscard("undo the previous save")) return;
        try { NativeSetlistService.Restore(_user, _game.TitleId, player, _undo); _undo = null; UndoButton.IsEnabled = false; _openedPlayer = null; ReadPlayer(); StatusText.Text = "Save undone; the preceding profile was restored."; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    internal event EventHandler? CloseRequested;
    private void CloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
