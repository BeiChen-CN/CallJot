using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CallJot;

public sealed partial class MainWindow
{
    private async Task ManageContacts(RecordingFile? file, Guid? preferred = null)
    {
        if (Database is not { } db || shielded || exiting) return;
        int generation = privacyGeneration;
        if (preferred.HasValue && !current.Settings.Contacts.Any(p => p.Id == preferred))
        { ShowError(current.Settings.English ? "Contact unavailable" : "联系人已变化，请重新搜索。"); return; }
        bool en = current.Settings.English;
        string[] sources = ["微信", "QQ", "腾讯会议", "飞书", "钉钉", "Discord", "Teams", "本地"];
        while (CanPresent(generation))
        {
            var search = new TextBox { PlaceholderText = en ? "Search name, account, notes or tags" : "搜索昵称、账号、备注、标签" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, search.PlaceholderText);
            var filter = new ComboBox { ItemsSource = new[] { en ? "All sources" : "全部来源" }.Concat(sources).ToArray(),
                SelectedIndex = file == null ? 0 : Array.IndexOf(sources, file.Source) + 1, IsEnabled = file == null };
            var list = new ListView { MaxHeight = 180, SelectionMode = ListViewSelectionMode.Single };
            var info = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
            var avatar = new Image { Width = 48, Height = 48, Visibility = Visibility.Collapsed };
            var timeline = new ListView { MaxHeight = 155, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, en ? "Contacts" : "联系人列表");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(timeline, en ? "Call history" : "通话时间线");
            var add = new Button { Content = en ? "Add contact" : "新增联系人" };
            var edit = new Button { Content = en ? "Edit" : "编辑资料", IsEnabled = false };
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { filter, add, edit } };
            var content = new StackPanel { Width = 408, Spacing = 8, Children = { search, controls, list, avatar, info, timeline } };
            var dialog = new ContentDialog { Title = file == null ? en ? "Contacts and call history" : "联系人与通话时间线" : en ? "Link this call" : "关联本次通话",
                Content = new ScrollViewer { Content = content }, PrimaryButtonText = file == null ? "" : en ? "Link" : "关联",
                SecondaryButtonText = file?.ContactProfileId != null ? en ? "Unlink" : "解除关联" : "", CloseButtonText = en ? "Close" : "关闭" };
            ContactProfile? changing = null;
            Guid? review = null;
            var tasks = new Button { Content = en ? "Commitments" : "联系人历史承诺", IsEnabled = false };
            content.Children.Add(tasks);
            var pair = new Button { Content = en ? "Link accounts" : "跨应用关联", IsEnabled = false };
            var history = new Button { Content = en ? "Review calls" : "历史回顾", IsEnabled = false };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pair, history } };
            content.Children.Add(actions);
            ContactProfile? pairProfile = null, reviewProfile = null;
            pair.Click += (_, _) => { pairProfile = list.SelectedItem as ContactProfile; dialog.Hide(); };
            history.Click += (_, _) => { reviewProfile = list.SelectedItem as ContactProfile; dialog.Hide(); };
            tasks.Click += (_, _) => { review = (list.SelectedItem as ContactProfile)?.Id; dialog.Hide(); };
            bool create = false;
            RecordingFile? selectedFile = null;
            RecordingFile[] calls = [];
            add.Click += (_, _) => { create = true; dialog.Hide(); };
            edit.Click += (_, _) => { changing = list.SelectedItem as ContactProfile; dialog.Hide(); };
            timeline.ItemClick += (_, e) =>
            {
                if (e.ClickedItem is ListViewItem { Tag: RecordingFile recording }) { selectedFile = recording; dialog.Hide(); }
            };
            list.SelectionChanged += (_, _) =>
            {
                var p = list.SelectedItem as ContactProfile;
                edit.IsEnabled = p != null;
                tasks.IsEnabled = p?.Enabled == true;
                pair.IsEnabled = p?.Source is "微信" or "QQ";
                history.IsEnabled = p?.Enabled == true;
                dialog.IsPrimaryButtonEnabled = p?.Enabled == true;
                calls = p?.Enabled != true ? [] : recordings.Where(f => !f.Protected && f.OriginalPath == null && f.ContactProfileId == p.Id && f.Source == p.Source)
                    .OrderByDescending(f => f.Created).ToArray();
                timeline.Items.Clear();
                foreach (var call in calls) timeline.Items.Add(new ListViewItem { Tag = call, Content = $"{call.Created.ToLocalTime():yyyy-MM-dd HH:mm} · {call.Duration} · {call.Name}" });
                avatar.Visibility = Visibility.Collapsed;
                if (p != null && File.Exists(p.Avatar))
                {
                    avatar.Source = new BitmapImage(new Uri(p.Avatar)) { DecodePixelWidth = 96 };
                    avatar.Visibility = Visibility.Visible;
                }
                info.Text = p == null ? "" : $"{calls.Length} {(en ? "recordings" : "份录制")} · {p.Tags}\n{p.Note}";
            };
            void Refresh()
            {
                string query = search.Text.Trim();
                var profiles = current.Settings.Contacts.Where(p => (filter.SelectedIndex == 0 || p.Source == filter.SelectedItem as string) &&
                    p.Matches(query)).ToArray();
                list.ItemsSource = profiles;
                int index = Array.FindIndex(profiles, p => p.Id == (preferred ?? file?.ContactProfileId));
                list.SelectedIndex = profiles.Length == 0 ? -1 : Math.Max(0, index);
                if (index > 0) list.ScrollIntoView(profiles[index]);
                if (profiles.Length == 0) { info.Text = en ? "No matching contacts" : "没有匹配的联系人"; dialog.IsPrimaryButtonEnabled = false; }
            }
            search.TextChanged += (_, _) => Refresh();
            filter.SelectionChanged += (_, _) => Refresh();
            Refresh();
            var result = await ShowDialogAsync(dialog);
            if (!CanPresent(generation)) return;
            preferred = (list.SelectedItem as ContactProfile)?.Id;
            if (review.HasValue) { await ManageCommitments(db, null, review); return; }
            if (pairProfile != null) { await PairProfilesAsync(pairProfile, db); continue; }
            if (reviewProfile != null) { await CrossCallReviewAsync(db, reviewProfile); return; }
            if (create || changing != null)
            {
                await EditProfileAsync(changing ?? new() { Name = file?.Contact ?? "", Source = file?.Source ?? (filter.SelectedIndex > 0 ? (string)filter.SelectedItem : sources[0]) }, sources, !create || file != null);
                continue;
            }
            if (selectedFile != null) await OpenTranscriptAsync(selectedFile);
            else if (file != null && result is ContentDialogResult.Primary or ContentDialogResult.Secondary)
            {
                var target = result == ContentDialogResult.Primary ? (ContactProfile)list.SelectedItem : null;
                await WriteLibrary(() => Task.Run(() => db.LinkContact(file, target)));
                ReloadList();
            }
            return;
        }
    }

    private async Task EditProfileAsync(ContactProfile profile, string[] sources, bool lockSource)
    {
        var panel = new StackPanel { Width = 380, Spacing = 10 };
        var source = new ComboBox { Header = "通话来源", ItemsSource = sources, SelectedItem = profile.Source, IsEnabled = !lockSource };
        var enabled = new CheckBox { Content = "启用此联系人偏好", IsChecked = profile.Enabled };
        panel.Children.Add(source);
        panel.Children.Add(enabled);
        var allowRecall = new CheckBox { Content = "身份匹配时在录制确认窗显示本人未决事项", IsChecked = profile.AllowRecall };
        panel.Children.Add(allowRecall);
        TextBox Field(string label, string value, int limit)
        {
            var box = new TextBox { Header = label, Text = value, MaxLength = limit, AcceptsReturn = limit >= 512, TextWrapping = TextWrapping.Wrap, MaxHeight = 120 };
            panel.Children.Add(box);
            return box;
        }
        var name = Field("显示名称", profile.Name, 64);
        var account = Field("微信原始 ID 或 QQ 号 · 留空仅手动关联", profile.Account, 128);
        if (!string.IsNullOrEmpty(profile.Account)) account.IsReadOnly = true;
        var tags = Field("标签", profile.Tags, 256);
        var note = Field("备注", profile.Note, 2048);
        var avatar = Field("本机头像路径 · 清空移除", profile.Avatar, 480);
        var chooseAvatar = new Button { Content = "选择头像" };
        panel.Children.Add(chooseAvatar);
        chooseAvatar.Click += async (_, _) =>
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(extension);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            int generation = privacyGeneration;
            if (await picker.PickSingleFileAsync() is { } image && CanPresent(generation)) avatar.Text = image.Path;
        };
        var vocabulary = Field("个人热词 · 每行一个", profile.Vocabulary, 512);
        var template = Field("摘要模板 · 留空继承全局", profile.Template, 4096);
        var folder = Field("录制目录 · 留空继承全局", profile.Folder, 480);
        var browse = new Button { Content = "选择目录" };
        browse.Click += async (_, _) => { if (await PickRecordingFolderAsync() is { } path) folder.Text = path; };
        panel.Children.Add(browse);
        var audio = new ComboBox { Header = "录音格式", ItemsSource = new[] { "使用全局", "WAV", "MP3", "M4A", "FLAC", "Opus" }, SelectedIndex = (int?)profile.Audio + 1 ?? 0 };
        var video = new ComboBox { Header = "视频格式", ItemsSource = new[] { "使用全局", "MP4", "WMV" }, SelectedIndex = (int?)profile.Video + 1 ?? 0 };
        panel.Children.Add(audio);
        panel.Children.Add(video);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var editor = new ContentDialog { Title = "联系人资料", Content = new StackPanel { Children = { error, new ScrollViewer { MaxHeight = 390, Content = panel } } }, PrimaryButtonText = "保存", CloseButtonText = "取消" };
        ContactList updated = [];
        editor.PrimaryButtonClick += (_, args) =>
        {
            var next = profile with { Name = name.Text.Trim(), Source = (string)source.SelectedItem, Enabled = enabled.IsChecked == true,
                Account = account.Text.Trim(), Avatar = avatar.Text.Trim(), Tags = tags.Text.Trim(), Note = note.Text.Trim(), Folder = folder.Text.Trim(),
                AllowRecall = allowRecall.IsChecked == true && account.Text.Trim().Length > 0 && (profile.Account.Length == 0 || account.Text.Trim() == profile.Account),
                Vocabulary = vocabulary.Text.Trim(), Template = template.Text.Trim(), Audio = audio.SelectedIndex > 0 ? (AudioFormat)(audio.SelectedIndex - 1) : null,
                Video = video.SelectedIndex > 0 ? (VideoFormat)(video.SelectedIndex - 1) : null };
            updated = [.. current.Settings.Contacts.Where(p => p.Id != profile.Id), next];
            if (!ContactProfile.Valid(updated) || next.Avatar.Length > 0 && !File.Exists(next.Avatar) || next.Folder.Length > 0 && !Directory.Exists(next.Folder))
            { args.Cancel = true; error.Text = "请检查名称、来源账号是否有效且唯一，头像与录制目录须在本机存在。"; }
        };
        if (await ShowDialogAsync(editor) == ContentDialogResult.Primary && !exiting && await Configure(current.Settings with { Contacts = updated })) ReloadList();
    }
}
