using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;

namespace RouterFirmwareInstaller
{
    internal sealed class SshFavoritesPane
    {
        private readonly Window owner;
        private List<SshCommandFolder> folders;
        private readonly Action save;
        private readonly Action<string> fill;
        private readonly Grid root;
        private readonly ListBox folderList;
        private readonly ListBox commandList;
        private SshCommandFolder Folder { get { return folderList.SelectedItem as SshCommandFolder; } }
        private SshFavorite Selected { get { return commandList.SelectedItem as SshFavorite; } }
        public FrameworkElement View { get { return root; } }
        public IReadOnlyList<SshCommandFolder> Folders { get { return folders; } }
        public SshCommandFolder LastQuickFolder { get; set; }

        public SshFavoritesPane(Window owner, List<SshCommandFolder> folders, Action save, Action<string> fill,
            Action import, Action export)
        {
            this.owner = owner;
            this.folders = folders;
            this.save = save;
            this.fill = fill;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("SshFavoritesLayout"))
                root = (Grid)XamlReader.Load(resource);
            folderList = Get<ListBox>("Folders");
            commandList = Get<ListBox>("Commands");
            folderList.SelectionChanged += (sender, args) => RefreshCommands(null);
            commandList.SelectionChanged += (sender, args) => UpdateActions();
            commandList.MouseDoubleClick += (sender, args) => Apply();
            commandList.KeyDown += (sender, args) =>
            {
                if (args.Key != Key.Enter || Selected == null) return;
                args.Handled = true;
                Apply();
            };
            Get<Button>("AddFolder").Click += (sender, args) => EditFolder(null);
            Get<Button>("RenameFolder").Click += (sender, args) => EditFolder(Folder);
            Get<Button>("DeleteFolder").Click += (sender, args) =>
            {
                if (Folder == null || !InstallerDialog.Confirm(owner, "删除收藏文件夹", "此文件夹中的命令也会一并删除。",
                    "删除文件夹", Folder.Name)) return;
                folders.Remove(Folder);
                RefreshFolders(null);
                save();
            };
            Get<Button>("AddCommand").Click += (sender, args) => Add("");
            Get<Button>("ImportFavorites").Click += (sender, args) => import();
            Get<Button>("ExportFavorites").Click += (sender, args) => export();
            Get<Button>("Apply").Click += (sender, args) => Apply();
            Get<Button>("Edit").Click += (sender, args) => EditCommand();
            Get<Button>("Move").Click += (sender, args) => Move();
            Get<Button>("Delete").Click += (sender, args) =>
            {
                if (Selected == null || !InstallerDialog.Confirm(owner, "删除收藏命令", "要从收藏中删除这条命令吗？",
                    "删除命令", Selected.Name)) return;
                Folder.Commands.Remove(Selected);
                RefreshCommands(null);
                save();
            };
            RefreshFolders(null);
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }

        public void ReplaceFolders(List<SshCommandFolder> updated)
        {
            string selected = Folder == null ? null : Folder.Name;
            string lastQuick = LastQuickFolder == null ? null : LastQuickFolder.Name;
            folders = updated;
            LastQuickFolder = folders.FirstOrDefault(folder => folder.Name == lastQuick);
            RefreshFolders(folders.FirstOrDefault(folder => folder.Name == selected));
        }

        private void UpdateActions()
        {
            var item = Selected;
            Get<TextBox>("Preview").Text = item == null ? "" : item.Text;
            Get<Button>("Apply").IsEnabled = Get<Button>("Edit").IsEnabled = Get<Button>("Delete").IsEnabled = item != null;
            Get<Button>("Move").IsEnabled = item != null && folders.Count > 1;
            Get<Button>("RenameFolder").IsEnabled = Get<Button>("DeleteFolder").IsEnabled = Folder != null;
        }

        private void RefreshFolders(SshCommandFolder selected)
        {
            folderList.ItemsSource = null;
            folderList.ItemsSource = folders;
            folderList.SelectedItem = selected ?? folders.FirstOrDefault();
            RefreshCommands(null);
        }

        private void RefreshCommands(SshFavorite selected)
        {
            commandList.ItemsSource = null;
            if (Folder != null) commandList.ItemsSource = Folder.Commands;
            commandList.SelectedItem = selected;
            UpdateActions();
        }

        private void EditFolder(SshCommandFolder existing)
        {
            string name = SshDialogs.FolderName(owner, existing == null ? null : existing.Name);
            if (name == null) return;
            if (folders.Any(folder => folder != existing && String.Equals(folder.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            {
                InstallerDialog.Inform(owner, "文件夹名称已存在", "请给收藏文件夹换一个名称。");
                return;
            }
            var group = existing ?? new SshCommandFolder { Commands = new List<SshFavorite>() };
            group.Name = name;
            if (existing == null) folders.Add(group);
            RefreshFolders(group);
            save();
        }

        public void Add(string text, SshCommandFolder preferred = null)
        {
            if (preferred == null && Folder == null) EditFolder(null);
            var group = preferred ?? Folder;
            if (group == null) return;
            var item = SshDialogs.Favorite(owner, new SshFavorite { Name = "", Text = text }, folders, ref group);
            if (item == null || group == null) return;
            group.Commands.Add(item);
            if (Folder != group) RefreshFolders(group);
            RefreshCommands(item);
            save();
        }

        private void EditCommand()
        {
            var original = Selected;
            if (original == null) return;
            var folder = Folder;
            var updated = SshDialogs.Favorite(owner, original, null, ref folder);
            if (updated == null) return;
            Folder.Commands[Folder.Commands.IndexOf(original)] = updated;
            RefreshCommands(updated);
            save();
        }

        private void Move()
        {
            if (Selected == null) return;
            var original = Folder;
            var item = Selected;
            var button = Get<Button>("Move");
            var menu = SshContextMenu.Create(owner);
            menu.PlacementTarget = button;
            foreach (var folder in folders.Where(folder => folder != original))
            {
                var option = new MenuItem { Header = folder.Name };
                option.Click += (sender, args) =>
                {
                    original.Commands.Remove(item);
                    folder.Commands.Add(item);
                    RefreshFolders(folder);
                    RefreshCommands(item);
                    save();
                };
                menu.Items.Add(option);
            }
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void Apply() { if (Selected != null) fill(Selected.Text); }
    }
}
