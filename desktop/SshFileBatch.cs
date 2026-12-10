using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RouterFirmwareInstaller
{
    internal sealed class SshBatchResult
    {
        public int Files { get; set; }
        public int Directories { get; set; }
        public int Skipped { get; private set; }
        public int Failed { get; private set; }
        public readonly List<string> Notes = new List<string>();

        public void Note(string name, string reason, bool skipped)
        {
            if (skipped) Skipped++;
            else Failed++;
            if (Notes.Count < 6) Notes.Add(name + " · " + reason);
        }
    }

    internal sealed class SshFileBatch
    {
        private readonly SshRemoteFiles files;
        private readonly CancellationToken cancellation;
        private readonly Action<string, long, long?, int> report;
        public readonly SshBatchResult Result = new SshBatchResult();

        private sealed class WorkItem
        {
            public string Source;
            public string Folder;
            public SshRemoteEntry Entry;
        }

        public SshFileBatch(SshRemoteFiles files, Action<string, long, long?, int> report, CancellationToken cancellation)
        {
            this.files = files;
            this.report = report;
            this.cancellation = cancellation;
        }

        public async Task UploadAsync(string remoteDirectory, IEnumerable<string> selectedPaths)
        {
            var pending = new Stack<WorkItem>(selectedPaths.Distinct(StringComparer.OrdinalIgnoreCase).Reverse()
                .Select(path => new WorkItem { Source = path, Folder = remoteDirectory }));
            while (pending.Count != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var item = pending.Pop();
                string name = null;
                try
                {
                    string localPath = item.Source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    name = Path.GetFileName(localPath);
                    if (String.IsNullOrEmpty(name)) throw new IOException("请选择磁盘下的文件夹。");
                    var attributes = File.GetAttributes(localPath);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        Result.Note(name, "跳过链接或联接点。", true);
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        Report(name, 0, null);
                        await files.CreateDirectoryAsync(item.Folder, name, cancellation);
                        string target = SshRemoteFiles.Child(item.Folder, name);
                        foreach (string child in Directory.GetFileSystemEntries(localPath).Reverse())
                            pending.Push(new WorkItem { Source = child, Folder = target });
                        Result.Directories++;
                    }
                    else
                    {
                        long size = new FileInfo(localPath).Length;
                        Report(name, 0, size);
                        await files.UploadAsync(item.Folder, localPath, bytes => Report(name, bytes, size), cancellation);
                        Result.Files++;
                    }
                }
                catch (Exception error)
                {
                    if (!IsFileError(error)) throw;
                    cancellation.ThrowIfCancellationRequested();
                    Result.Note(name ?? item.Source, error.Message, false);
                }
            }
        }

        public async Task DownloadAsync(string remoteDirectory, IEnumerable<SshRemoteEntry> selected, string localDirectory)
        {
            var pending = new Stack<WorkItem>(selected.Reverse()
                .Select(entry => new WorkItem { Source = remoteDirectory, Folder = localDirectory, Entry = entry }));
            while (pending.Count != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var item = pending.Pop();
                var entry = item.Entry;
                if (entry.IsLink || (!entry.IsDirectory && !entry.IsFile))
                {
                    Result.Note(entry.Name, "跳过链接或特殊文件。", true);
                    continue;
                }
                try
                {
                    string localPath = LocalChild(item.Folder, entry.Name);
                    if (entry.IsDirectory)
                    {
                        if (File.Exists(localPath) || IsLink(localPath))
                        {
                            Result.Note(entry.Name, "本地已有同名文件或链接。", true);
                            continue;
                        }
                        Report(entry.Name, 0, null);
                        var page = await files.ReadDirectoryAsync(SshRemoteFiles.Child(item.Source, entry.Name), true, cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        Directory.CreateDirectory(localPath);
                        foreach (var child in page.Entries.Reverse())
                            pending.Push(new WorkItem { Source = page.Path, Folder = localPath, Entry = child });
                        Result.Directories++;
                    }
                    else
                    {
                        if (File.Exists(localPath) || Directory.Exists(localPath) || IsLink(localPath))
                        {
                            Result.Note(entry.Name, "本地已有同名项。", true);
                            continue;
                        }
                        Report(entry.Name, 0, entry.Bytes);
                        await files.DownloadTreeFileAsync(item.Source, entry.Name, localPath, bytes => Report(entry.Name, bytes, entry.Bytes), cancellation);
                        Result.Files++;
                    }
                }
                catch (Exception error)
                {
                    if (!IsFileError(error)) throw;
                    cancellation.ThrowIfCancellationRequested();
                    Result.Note(entry.Name, error.Message, false);
                }
            }
        }

        private static bool IsFileError(Exception error)
        {
            return error is IOException || error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException;
        }

        private static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static string LocalChild(string parent, string name)
        {
            if (String.IsNullOrEmpty(name) || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(name, @"\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new IOException("文件名不能在 Windows 中使用。");
            if (IsLink(parent)) throw new IOException("本地目标文件夹是链接或联接点。");
            return Path.Combine(parent, name);
        }

        private void Report(string name, long bytes, long? total)
        {
            report(name, bytes, total, Result.Files);
        }
    }
}
