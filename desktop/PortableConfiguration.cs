using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;

namespace RouterFirmwareInstaller
{
    internal sealed class PortableConfiguration
    {
        private const string SettingsFormat = "router-firmware-installer/configuration";
        private const string FavoritesFormat = "router-firmware-installer/favorites";
        private const int CurrentVersion = 1;
        private const int FileLimit = 16 * 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public string Format { get; set; }
        public int Version { get; set; }
        public InstallerLayout.PortablePreferences Preferences { get; set; }
        public List<Device> Devices { get; set; }
        public List<SshCommandFolder> Folders { get; set; }

        public sealed class Device
        {
            public string Name { get; set; }
            public string Host { get; set; }
            public int Port { get; set; }
            public string User { get; set; }

            public SshTarget Target()
            {
                return SshTarget.Parse(Host ?? "", Port.ToString(), User ?? "", null);
            }
        }

        public static PortableConfiguration Export(SshWorkspaceData data, InstallerLayout layout)
        {
            return new PortableConfiguration
            {
                Format = layout == null ? FavoritesFormat : SettingsFormat, Version = CurrentVersion,
                Preferences = layout == null ? null : layout.ExportPreferences(),
                Devices = layout == null ? null : data.Devices.Select(profile => new Device
                    { Name = profile.Name, Host = profile.Host, User = profile.User, Port = profile.Port }).ToList(),
                Folders = data.Folders
            };
        }

        public static PortableConfiguration Read(string path, bool settings)
        {
            string json;
            using (var file = File.OpenRead(path))
            {
                if (file.Length > FileLimit) throw new InvalidDataException("导入文件超过 16 MiB。");
                using (var reader = new StreamReader(file, Utf8)) json = reader.ReadToEnd();
            }
            var package = Serializer().Deserialize<PortableConfiguration>(json);
            if (package == null || package.Format != (settings ? SettingsFormat : FavoritesFormat))
                throw new InvalidDataException(settings ? "请选择路舟导出的配置备份。" : "请选择路舟导出的命令收藏文件。");
            if (package.Version != CurrentVersion)
                throw new InvalidDataException("当前客户端无法读取这个版本的备份文件。");
            package.Validate();
            return package;
        }

        public void Write(string path)
        {
            Validate();
            string json = Serializer().Serialize(this);
            if (Utf8.GetByteCount(json) > FileLimit) throw new InvalidDataException("导出文件超过 16 MiB。");
            string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staged, json, Utf8);
                if (File.Exists(path)) File.Replace(staged, path, null);
                else File.Move(staged, path);
            }
            finally
            {
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = FileLimit, RecursionLimit = 32 };
        }

        private void Validate()
        {
            if (Folders == null || Folders.Any(folder => folder == null || String.IsNullOrWhiteSpace(folder.Name) ||
                folder.Commands == null || folder.Commands.Any(command => command == null ||
                    String.IsNullOrWhiteSpace(command.Name) || String.IsNullOrWhiteSpace(command.Text) ||
                    command.Text.IndexOf('\0') >= 0)))
                throw new InvalidDataException("备份中的命令收藏不完整。");
            if (Format == SettingsFormat)
            {
                if (Preferences == null || !Preferences.IsValid() || Devices == null ||
                    Devices.Any(device => device == null || String.IsNullOrWhiteSpace(device.Name)))
                    throw new InvalidDataException("备份中的配置不完整或有无效设置。");
                foreach (var device in Devices) device.Target();
            }
        }

        public SshWorkspaceData MergeInto(SshWorkspaceData current)
        {
            var result = new SshWorkspaceData { Devices = new List<SshProfile>(current.Devices),
                Folders = MergeFolders(current.Folders), ImportId = current.ImportId,
                ImportedPreferences = current.ImportedPreferences };
            if (Format == SettingsFormat)
            {
                result.ImportId = Guid.NewGuid().ToString("N");
                result.ImportedPreferences = Preferences;
                var seen = new HashSet<Tuple<string, string>>(current.Devices.Select(profile =>
                    Tuple.Create(profile.Name, profile.Target().Display)));
                foreach (var device in Devices)
                {
                    var target = device.Target();
                    if (seen.Add(Tuple.Create(device.Name, target.Display)))
                        result.Devices.Add(new SshProfile { Id = Guid.NewGuid().ToString("N"), Name = device.Name,
                            Host = target.Host, Port = target.Port, User = target.User });
                }
            }
            return result;
        }

        private List<SshCommandFolder> MergeFolders(List<SshCommandFolder> current)
        {
            var result = current.Select(folder => new SshCommandFolder { Name = folder.Name,
                Commands = new List<SshFavorite>(folder.Commands) }).ToList();
            var byName = new Dictionary<string, SshCommandFolder>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var folder in result)
                if (!byName.ContainsKey(folder.Name)) byName.Add(folder.Name, folder);
            foreach (var group in Folders.GroupBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                SshCommandFolder destination;
                if (!byName.TryGetValue(group.Key, out destination))
                {
                    destination = new SshCommandFolder { Name = group.Key, Commands = new List<SshFavorite>() };
                    result.Add(destination);
                    byName.Add(destination.Name, destination);
                }
                var seen = new HashSet<Tuple<string, string>>(destination.Commands.Select(command => Tuple.Create(command.Name, command.Text)));
                foreach (var command in group.SelectMany(folder => folder.Commands))
                    if (seen.Add(Tuple.Create(command.Name, command.Text))) destination.Commands.Add(command);
            }
            return result;
        }

        private const string JsonFilter = "路舟备份 (*.json)|*.json";

        public static string ChooseImport(Window owner, bool settings)
        {
            var picker = new OpenFileDialog { Title = settings ? "导入配置" : "导入收藏",
                Filter = JsonFilter, DefaultExt = ".json", CheckFileExists = true };
            return picker.ShowDialog(owner) == true ? picker.FileName : null;
        }

        public static void ExportToFile(Window owner, SshWorkspaceStore store, InstallerLayout layout)
        {
            bool settings = layout != null;
            string label = settings ? "配置" : "收藏";
            var picker = new SaveFileDialog { Title = "导出" + label, Filter = JsonFilter,
                FileName = "路舟-" + (settings ? "配置" : "命令收藏") + "-" + DateTime.Now.ToString("yyyy-MM-dd"),
                DefaultExt = ".json", AddExtension = true };
            if (picker.ShowDialog(owner) != true) return;
            try
            {
                if (store.LoadError != null) throw new IOException(store.LoadError);
                Export(store.Data, layout).Write(picker.FileName);
                InstallerDialog.Inform(owner, "已导出" + label, settings
                    ? "备份包含界面设置、SSH 设备和命令收藏。新电脑首次连接时需要重新输入密码或选择私钥。"
                    : "已导出所有收藏文件夹和命令。", picker.FileName);
            }
            catch (Exception error)
            {
                if (!IsTransferError(error)) throw;
                InstallerDialog.Inform(owner, "导出失败", error.Message);
            }
        }

        public static bool IsTransferError(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is FormatException || error is InvalidOperationException || error is OverflowException;
        }
    }
}
