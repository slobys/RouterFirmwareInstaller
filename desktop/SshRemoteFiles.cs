using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RouterFirmwareInstaller
{
    internal sealed class SshRemoteEntry
    {
        private sealed class FileFormat
        {
            public readonly string Label;
            public readonly string Icon;

            public FileFormat(string label, string icon)
            {
                Label = label;
                Icon = icon;
            }
        }

        private static readonly Dictionary<string, FileFormat> Formats = BuildFormats();
        private readonly char kind;

        public string Name { get; private set; }
        public string Type { get; private set; }
        public string Icon { get; private set; }
        public long? Bytes { get; private set; }
        public string Modified { get; private set; }
        public long? ModifiedSeconds { get; set; }
        public string Permissions { get; set; }
        public string OwnerGroup { get; set; }
        public bool IsLink { get; private set; }
        public bool IsDirectory { get { return kind == 'd'; } }
        public bool IsFile { get { return kind == 'f'; } }
        public string Size { get { return IsFile && Bytes.HasValue ? Bytes.Value.ToString("N0") + " B" : ""; } }

        public SshRemoteEntry(string name, string remoteKind, long? bytes, string modified)
        {
            Name = name;
            kind = remoteKind.Length == 0 ? 'o' : remoteKind[0];
            IsLink = remoteKind.EndsWith(":l", StringComparison.Ordinal);
            Bytes = IsLink ? null : bytes;
            Modified = modified;

            if (IsDirectory)
            {
                Icon = "Folder";
                Type = IsLink ? "目录链接" : "文件夹";
                return;
            }

            if (IsFile)
            {
                // Linux filenames may contain characters that Windows path APIs interpret differently.
                int dot = name.LastIndexOf('.');
                string extension = dot > 0 && dot < name.Length - 1 ? name.Substring(dot) : "";
                int previousDot = dot > 0 ? name.LastIndexOf('.', dot - 1) : -1;
                FileFormat format;
                if (!Formats.TryGetValue(name, out format) &&
                    !(previousDot > 0 && Formats.TryGetValue(name.Substring(previousDot), out format)))
                    Formats.TryGetValue(extension, out format);
                Icon = format == null ? "Document" : format.Icon;
                Type = IsLink ? "文件链接" : format != null ? format.Label :
                    extension.Length == 0 ? "无扩展名" : extension + " 文件";
                return;
            }

            Icon = "Special";
            if (IsLink) { Type = "符号链接"; return; }
            switch (kind)
            {
                case 'p': Type = "命名管道"; break;
                case 's': Type = "套接字"; break;
                case 'b': Type = "块设备"; break;
                case 'c': Type = "字符设备"; break;
                default: Type = "特殊文件"; break;
            }
        }

        private static Dictionary<string, FileFormat> BuildFormats()
        {
            var formats = new Dictionary<string, FileFormat>(StringComparer.OrdinalIgnoreCase);
            AddFormats(formats, "Shell 脚本", "Code", ".sh .bash .ash .zsh .fish .profile .bashrc .bash_profile .zshrc");
            AddFormats(formats, "Python 脚本", "Code", ".py .pyw");
            AddFormats(formats, "Lua 脚本", "Code", ".lua");
            AddFormats(formats, "批处理脚本", "Code", ".bat .cmd");
            AddFormats(formats, "PowerShell 脚本", "Code", ".ps1 .psm1");
            AddFormats(formats, "源代码", "Code", ".c .h .cpp .hpp .cs .java .go .rs .js .mjs .ts .php .rb .pl .html .css");
            AddFormats(formats, "构建文件", "Code", "Dockerfile Containerfile Makefile");
            AddFormats(formats, "配置文件", "Settings", ".conf .cfg .ini .toml .cnf .config .env .properties .gitconfig");
            AddFormats(formats, "JSON 数据", "Data", ".json .jsonl .ndjson");
            AddFormats(formats, "YAML 文件", "Data", ".yaml .yml");
            AddFormats(formats, "XML 文件", "Data", ".xml");
            AddFormats(formats, "日志文件", "Document", ".log .log.gz .log.xz");
            AddFormats(formats, "文本文件", "Document", ".txt README LICENSE CHANGELOG");
            AddFormats(formats, "Markdown 文档", "Document", ".md .markdown");
            AddFormats(formats, "PDF 文档", "Document", ".pdf");
            AddFormats(formats, "文档", "Document", ".doc .docx .odt .rtf");
            AddFormats(formats, "电子表格", "Data", ".xls .xlsx .ods .csv .tsv");
            AddFormats(formats, "演示文稿", "Document", ".ppt .pptx .odp");
            AddFormats(formats, "数据库", "Data", ".db .sqlite .sqlite3 .db3");
            AddFormats(formats, "SQL 文件", "Data", ".sql .sql.gz");
            AddFormats(formats, "图片", "Picture", ".jpg .jpeg .png .gif .webp .svg .ico .bmp .tiff .heic .avif");
            AddFormats(formats, "音频", "Media", ".mp3 .wav .flac .ogg .m4a .aac .opus");
            AddFormats(formats, "视频", "Media", ".mp4 .mkv .avi .mov .webm .m4v .mpeg");
            AddFormats(formats, "归档或压缩包", "Archive", ".zip .7z .rar .tar .gz .tgz .xz .bz2 .zst .lz4");
            AddFormats(formats, "磁盘镜像", "Disk", ".img .img.gz .img.xz .img.zst .iso .qcow2 .vhd .vhdx .vmdk");
            AddFormats(formats, "文件系统镜像", "Disk", ".ubi .ubifs .squashfs .ext4");
            AddFormats(formats, "固件镜像", "Disk", ".itb .trx");
            AddFormats(formats, "软件包", "Package", ".ipk .apk .deb .rpm .msi");
            AddFormats(formats, "可执行文件", "Code", ".exe .com .elf .run");
            AddFormats(formats, "共享库", "Package", ".so .dll .dylib");
            AddFormats(formats, "二进制文件", "Document", ".bin .dat");
            AddFormats(formats, "证书文件", "Document", ".crt .cer .p12 .pfx");
            AddFormats(formats, "PEM 文件", "Document", ".pem");
            return formats;
        }

        private static void AddFormats(Dictionary<string, FileFormat> formats, string label, string icon, string names)
        {
            var format = new FileFormat(label, icon);
            foreach (string name in names.Split(' ')) formats.Add(name, format);
        }
    }

    internal sealed class SshRemoteDirectory
    {
        public string Path { get; set; }
        public SshRemoteEntry[] Entries { get; set; }
    }

    internal sealed class SshQuickDeleteResult
    {
        public readonly HashSet<string> Staged = new HashSet<string>(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Failed = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    internal sealed class SshRemoteFiles
    {
        internal const int EditorLimit = 4 * 1024 * 1024;
        private const string EditStamp = "stat -L -c '%d:%i:%f:%u:%g:%h:%s:%y:%z' \"$p\"";
        private const string EditConflict = "printf '%s\\n' '远端文件已变化。请先另存本地修改，再重新打开文件。' >&2; exit 1";
        private const string EnterPhysicalDirectory = "CDPATH=; cd -P \"$1\" || exit; " +
            "[ \"$PWD\" = \"$1\" ] || { printf '%s\\n' '远端文件夹已变化或指向链接。' >&2; exit 1; }; ";
        private const string FindTerminalDirectory = SshShellDirectory.ReadStartTime +
            "rfi_shell_cwd() { proc=/proc/$1; CDPATH=; " +
            "[ \"$(rfi_start \"$proc\" 2>/dev/null)\" = \"$2\" ] && cd -P \"$proc/cwd\" 2>/dev/null && " +
            "[ \"$(rfi_start \"$proc\" 2>/dev/null)\" = \"$2\" ]; }; ";
        private const string EnterTerminalDirectory = FindTerminalDirectory +
            "if ! rfi_shell_cwd \"$2\" \"$3\"; then cd -P \"$1\" || exit; fi; ";
        private const string CheckMounts = "rfi_unmounted() { RFI_DELETE_PATH=\"$1\" awk " +
            "'function decoded(s,    i,c,n,out) { for (i=1; i<=length(s); i++) { c=substr(s,i,1); " +
            "if (c==sprintf(\"%c\",92)) { n=substr(s,i+1,3); if (n==\"040\") c=\" \"; else if (n==\"011\") c=\"\\t\"; " +
            "else if (n==\"012\") c=\"\\n\"; else if (n!=\"134\") { out=out c; continue } i+=3 } out=out c } return out } " +
            "{ m=decoded($5); p=ENVIRON[\"RFI_DELETE_PATH\"]; if (m==p || index(m,p \"/\")==1) exit 1 }' /proc/self/mountinfo; }; ";
        private readonly SshTarget target;
        private readonly Func<string, CancellationToken, Task<string>> prompt;
        private readonly string directory;
        private readonly string sessionHostKeys;
        public string DeviceAddress { get { return target.Display; } }
        public SshShellDirectory TerminalShell { get; set; }

        public SshRemoteFiles(SshTarget target, Func<string, CancellationToken, Task<string>> prompt, string directory = null)
            : this(target, prompt, directory, null) { }

        internal SshRemoteFiles(SshTarget target, Func<string, CancellationToken, Task<string>> prompt, string directory, string sessionHostKeys)
        {
            this.target = target;
            this.prompt = prompt;
            this.directory = directory;
            this.sessionHostKeys = sessionHostKeys;
        }

        public Task<SshRemoteDirectory> ListAsync(string remotePath, CancellationToken cancellation)
        {
            return ReadDirectoryAsync(remotePath, false, cancellation);
        }

        public Task<SshRemoteDirectory> ReadDirectoryAsync(string remotePath, bool requirePhysical, CancellationToken cancellation)
        {
            return ListDirectoryAsync(remotePath, requirePhysical ? EnterPhysicalDirectory : "CDPATH=; cd -P \"$1\" || exit; ", cancellation);
        }

        public Task<SshRemoteDirectory> FollowTerminalAsync(string fallback, CancellationToken cancellation)
        {
            var shell = TerminalShell;
            return shell == null ? ListAsync(fallback, cancellation) :
                ListDirectoryAsync(fallback, EnterTerminalDirectory, cancellation, shell.Pid, shell.StartTime);
        }

        public async Task<SshSystemSample> ReadSystemAsync(CancellationToken cancellation)
        {
            var shell = TerminalShell;
            string readDirectory = shell == null ? "" : FindTerminalDirectory +
                "(rfi_shell_cwd \"$1\" \"$2\" && printf '%s' \"$PWD\"); ";
            const string readResources = "printf '\\000'; LC_ALL=C; export LC_ALL; " +
                "if [ -r /proc/uptime ]; then IFS= read -r line < /proc/uptime && printf 'uptime %s\\n' \"$line\"; fi; " +
                "if [ -r /proc/loadavg ]; then IFS= read -r line < /proc/loadavg && printf 'load %s\\n' \"$line\"; fi; " +
                "if [ -r /proc/stat ]; then IFS= read -r line < /proc/stat && printf '%s\\n' \"$line\"; fi; " +
                "if [ -r /proc/meminfo ]; then while IFS= read -r line; do case \"$line\" in " +
                "MemTotal:*|MemAvailable:*|MemFree:*|Buffers:*|Cached:*|SReclaimable:*|Shmem:*|SwapTotal:*|SwapFree:*) " +
                "printf '%s\\n' \"$line\";; esac; done < /proc/meminfo; fi; true";
            var arguments = shell == null ? new string[0] : new[] { shell.Pid, shell.StartTime };
            byte[] payload = await ReadOutputAsync(Command(readDirectory + readResources, arguments), 8192, cancellation);
            int delimiter = Array.IndexOf(payload, (byte)0);
            if (delimiter < 0) throw new IOException("远端返回的系统信息格式无效。");
            string workingDirectory = null;
            if (delimiter > 0 && payload[0] == '/')
            {
                try { workingDirectory = new UTF8Encoding(false, true).GetString(payload, 0, delimiter); }
                catch (DecoderFallbackException) { }
            }
            return SshSystemSample.Parse(Encoding.ASCII.GetString(payload, delimiter + 1, payload.Length - delimiter - 1), workingDirectory);
        }

        private async Task<SshRemoteDirectory> ListDirectoryAsync(string remotePath, string enter, CancellationToken cancellation, params string[] args)
        {
            string listing = "LC_ALL=C; export LC_ALL; " + enter +
                "printf '%s\\000' \"$PWD\"; " +
                "for f in .[!.]* ..?* *; do " +
                "if [ -d \"./$f\" ]; then kind=d; elif [ -f \"./$f\" ]; then kind=f; " +
                "elif [ -p \"./$f\" ]; then kind=p; elif [ -S \"./$f\" ]; then kind=s; " +
                "elif [ -b \"./$f\" ]; then kind=b; elif [ -c \"./$f\" ]; then kind=c; " +
                "elif [ -e \"./$f\" ] || [ -L \"./$f\" ]; then kind=o; else continue; fi; " +
                "if [ -L \"./$f\" ]; then kind=$kind:l; fi; " +
                "meta=$(stat -c '%s\t%Y\t%A\t%u\t%g\t%U\t%G' \"./$f\" 2>/dev/null) || meta=; " +
                "printf '%s\\000%s\\000%s\\000' \"$f\" \"$kind\" \"$meta\"; done";
            byte[] payload = await ReadOutputAsync(Command(listing, new[] { remotePath }.Concat(args).ToArray()), 8 * 1024 * 1024, cancellation);
            return ParseListing(payload);
        }

        private async Task<byte[]> ReadOutputAsync(string command, long limit, CancellationToken cancellation)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var content = new MemoryStream())
                    using (var ssh = new SshSession(target, directory, sessionHostKeys))
                    {
                        await ssh.RunFileAsync(command, null, content, limit, null, prompt, cancellation);
                        return content.ToArray();
                    }
                }
                catch (SshTransientConnectionException)
                {
                    if (attempt != 0) throw;
                }
                await Task.Delay(600, cancellation);
            }
        }

        private static SshRemoteDirectory ParseListing(byte[] payload)
        {
            string[] fields;
            try { fields = new UTF8Encoding(false, true).GetString(payload).Split('\0'); }
            catch (DecoderFallbackException) { throw new IOException("此目录包含非 UTF-8 文件名，无法安全显示。"); }
            if (fields.Length < 2 || !fields[0].StartsWith("/", StringComparison.Ordinal) ||
                fields[fields.Length - 1].Length != 0 || (fields.Length - 2) % 3 != 0)
                throw new IOException("远端返回的目录格式无效。");
            var entries = new List<SshRemoteEntry>();
            for (int i = 1; i < fields.Length - 1; i += 3)
            {
                string name = fields[i];
                if (name.Length == 0 || name == "." || name == ".." || name.Contains("/"))
                    throw new IOException("远端返回了无效的文件名。");
                string[] meta = fields[i + 2].Split('\t');
                long size, seconds;
                string modified = "";
                long? modifiedSeconds = null;
                if (meta.Length >= 2 && Int64.TryParse(meta[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) &&
                    seconds >= -62135510400L && seconds < 253402214400L)
                {
                    modified = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    modifiedSeconds = seconds;
                }
                var entry = new SshRemoteEntry(name, fields[i + 1],
                    Int64.TryParse(meta[0], NumberStyles.None, CultureInfo.InvariantCulture, out size) ? (long?)size : null, modified)
                    { ModifiedSeconds = modifiedSeconds };
                if (meta.Length == 7)
                {
                    entry.Permissions = meta[2];
                    entry.OwnerGroup = AccountName(meta[5], meta[3]) + "/" + AccountName(meta[6], meta[4]);
                }
                entries.Add(entry);
            }
            return new SshRemoteDirectory
            {
                Path = fields[0], Entries = entries.OrderByDescending(entry => entry.IsDirectory)
                    .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray()
            };
        }

        private static string AccountName(string name, string id)
        {
            return String.IsNullOrEmpty(name) || name == "UNKNOWN" || name == "?" ? id : name;
        }

        public Task DownloadAsync(string remotePath, string localPath, bool replace, Action<long> progress, CancellationToken cancellation)
        {
            const string download = "[ -f \"$1\" ] || { printf '%s\\n' 'Remote path is not a regular file.' >&2; exit 1; }; cat \"$1\"";
            return ReceiveFileAsync(Command(download, remotePath), localPath, replace, progress, cancellation);
        }

        public async Task<SshFileSnapshot> ReadForEditAsync(string parent, string name, CancellationToken cancellation)
        {
            CheckEntryName(name);
            const string read = "export LC_ALL=C; CDPATH=; cd -P \"$1\" || exit; p=./$2; " +
                "[ -f \"$p\" ] || { printf '%s\\n' '远端项目已不是普通文件。' >&2; exit 1; }; " +
                "stamp=$(" + EditStamp + ") || exit; " +
                "size=$(stat -L -c '%s' \"$p\") || exit; [ \"$size\" -le \"$3\" ] || " +
                "{ printf '%s\\n' '文件超过 4 MiB，请使用下载功能。' >&2; exit 1; }; " +
                "editable=0; if [ ! -L \"$p\" ] && [ -w \"$p\" ] && [ -w . ] && " +
                "[ \"$(stat -c '%h' \"$p\")\" = 1 ] && command -v sha256sum >/dev/null 2>&1; then editable=1; fi; " +
                "printf '%s\\000%s\\000' \"$stamp\" \"$editable\"; cat \"$p\" || exit; " +
                "[ \"$(" + EditStamp + ")\" = \"$stamp\" ] || { " + EditConflict + "; }";
            using (var buffer = new MemoryStream())
            using (var ssh = new SshSession(target, directory, sessionHostKeys))
            {
                await ssh.RunFileAsync(Command(read, parent, name, EditorLimit.ToString(CultureInfo.InvariantCulture)), null, buffer,
                    EditorLimit + 512, null, prompt, cancellation);
                byte[] data = buffer.ToArray();
                int end = Array.IndexOf(data, (byte)0);
                if (end <= 0 || end > 508 || data.Length < end + 3 || data[end + 2] != 0 ||
                    (data[end + 1] != '0' && data[end + 1] != '1'))
                    throw new IOException("远端文件信息格式无效。");
                if (data.Length - end - 3 > EditorLimit) throw new IOException("文件超过 4 MiB，请使用下载功能。");
                return new SshFileSnapshot(Encoding.ASCII.GetString(data, 0, end), data[end + 1] == '1',
                    data.Skip(end + 3).ToArray());
            }
        }

        public async Task<SshFileSnapshot> SaveEditAsync(string parent, string name, SshFileSnapshot original, byte[] content,
            CancellationToken cancellation)
        {
            CheckEntryName(name);
            if (!original.Writable) throw new IOException("这个远端文件只能读取。");
            if (content.Length > EditorLimit) throw new IOException("修改后超过 4 MiB，可以另存到本地。");
            const string save = "export LC_ALL=C; " + EnterPhysicalDirectory +
                "p=./$2; check() { [ \"$(pwd -P)\" = \"$1\" ] && [ ! -L \"$p\" ] && [ -f \"$p\" ] && [ -w \"$p\" ] && " +
                "[ \"$(" + EditStamp + ")\" = \"$3\" ] || return 1; " +
                "digest=$(sha256sum < \"$p\") && [ \"${digest%% *}\" = \"$4\" ]; }; " +
                "check \"$@\" || { cat >/dev/null; " + EditConflict + "; }; " +
                "stage=$(mktemp -d .router-edit.XXXXXXXX) || exit; tmp=$stage/content; " +
                "trap 'rm -f \"$tmp\"; rmdir \"$stage\"' 0; trap 'exit 1' HUP INT TERM; " +
                "meta=$(stat -c '%f:%u:%g' \"$p\") || exit; " +
                "if cp --version >/dev/null 2>&1; then cp --preserve=mode,ownership,xattr \"$p\" \"$tmp\" || exit; " +
                "else cp -p \"$p\" \"$tmp\" || exit; fi; " +
                "cat > \"$tmp\" || exit; digest=$(sha256sum < \"$tmp\") || exit; " +
                "[ \"${digest%% *}\" = \"$5\" ] || { printf '%s\\n' '上传内容校验失败。' >&2; exit 1; }; " +
                "[ \"$(stat -c '%f:%u:%g' \"$tmp\")\" = \"$meta\" ] || " +
                "{ printf '%s\\n' '无法保留文件的原有权限或所有者。' >&2; exit 1; }; " +
                "check \"$@\" || { " + EditConflict + "; }; mv -fT \"$tmp\" \"$p\" || exit; " + EditStamp;
            using (var input = new MemoryStream(content, false))
            using (var response = new MemoryStream())
            using (var ssh = new SshSession(target, directory, sessionHostKeys))
            {
                await ssh.RunFileAsync(Command(save, parent, name, original.Stamp, original.Hash, SshFileSnapshot.Digest(content)),
                    input, response, 512, null, prompt, cancellation);
                string stamp = Encoding.ASCII.GetString(response.ToArray()).TrimEnd('\r', '\n');
                if (String.IsNullOrWhiteSpace(stamp)) throw new IOException("未收到保存结果。请重新打开远端文件检查。");
                return new SshFileSnapshot(stamp, true, content);
            }
        }

        public Task DownloadTreeFileAsync(string remoteDirectory, string name, string localPath, Action<long> progress, CancellationToken cancellation)
        {
            const string download = EnterPhysicalDirectory +
                "p=./$2; [ ! -L \"$p\" ] && [ -f \"$p\" ] || { printf '%s\\n' '远端文件已变化。' >&2; exit 1; }; cat \"$p\"";
            return ReceiveFileAsync(Command(download, remoteDirectory, name), localPath, false, progress, cancellation);
        }

        private async Task ReceiveFileAsync(string command, string localPath, bool replace, Action<long> progress, CancellationToken cancellation)
        {
            string staged = Path.Combine(Path.GetDirectoryName(localPath), ".router-download-" + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (var content = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                using (var ssh = new SshSession(target, directory, sessionHostKeys))
                    await ssh.RunFileAsync(command, null, content, Int64.MaxValue, progress, prompt, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (replace && File.Exists(localPath)) File.Replace(staged, localPath, null);
                else File.Move(staged, localPath);
            }
            finally { File.Delete(staged); }
        }

        public async Task UploadAsync(string remoteDirectory, string localPath, Action<long> progress, CancellationToken cancellation)
        {
            const string upload = "LC_ALL=C; export LC_ALL; " + EnterPhysicalDirectory +
                "dest=./$2; if [ -e \"$dest\" ] || [ -L \"$dest\" ]; then printf '%s\\n' '远端已存在同名项。' >&2; exit 1; fi; " +
                "tmp=$(mktemp .router-upload.XXXXXXXX) || exit; trap 'rm -f \"$tmp\"' 0; trap 'exit 1' HUP INT TERM; " +
                "cat > \"$tmp\" || exit; " +
                "[ \"$(wc -c < \"$tmp\" | tr -d '[:space:]')\" = \"$3\" ] || { printf '%s\\n' 'The upload is incomplete.' >&2; exit 1; }; " +
                "ln -T \"$tmp\" \"$dest\"";
            using (var content = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
            using (var ssh = new SshSession(target, directory, sessionHostKeys))
            {
                string length = content.Length.ToString(CultureInfo.InvariantCulture);
                await ssh.RunFileAsync(Command(upload, remoteDirectory, Path.GetFileName(localPath), length), content, Stream.Null,
                    16384, progress, prompt, cancellation);
            }
        }

        public async Task CreateDirectoryAsync(string parent, string name, CancellationToken cancellation)
        {
            CheckEntryName(name);
            const string create = EnterPhysicalDirectory +
                "p=./$2; [ ! -L \"$p\" ] || { printf '%s\\n' '远端存在同名链接。' >&2; exit 1; }; " +
                "[ -d \"$p\" ] || mkdir \"$p\"";
            await MutateAsync(create, cancellation, parent, name);
        }

        public Task CreateNewDirectoryAsync(string parent, string name, CancellationToken cancellation)
        {
            CheckEntryName(name);
            const string create = EnterPhysicalDirectory +
                "p=./$2; [ ! -e \"$p\" ] && [ ! -L \"$p\" ] || { printf '%s\\n' '远端已存在同名项。' >&2; exit 1; }; mkdir \"$p\"";
            return MutateAsync(create, cancellation, parent, name);
        }

        public Task RenameAsync(string parent, string name, string replacement, CancellationToken cancellation)
        {
            CheckEntryName(name);
            CheckEntryName(replacement);
            if (String.Equals(name, replacement, StringComparison.Ordinal)) return Task.FromResult(0);
            const string rename = EnterPhysicalDirectory +
                "src=./$2; dest=./$3; [ ! -e \"$dest\" ] && [ ! -L \"$dest\" ] || { printf '%s\\n' '远端已存在同名项。' >&2; exit 1; }; " +
                "mv -nT \"$src\" \"$dest\" || exit; " +
                "[ ! -e \"$src\" ] && [ ! -L \"$src\" ] || { printf '%s\\n' '源名称仍存在，未完成重命名。' >&2; exit 1; }";
            return MutateAsync(rename, cancellation, parent, name, replacement);
        }

        public Task DeleteEntryAsync(string parent, string name, bool includeContents, CancellationToken cancellation)
        {
            CheckEntryName(name);
            string delete = EnterPhysicalDirectory + "p=./$2; " +
                (includeContents ? "[ -d \"$p\" ] && [ ! -L \"$p\" ] || { printf '%s\\n' '所选文件夹已变化，请刷新后重试。' >&2; exit 1; }; rm -rf -- \"$p\"" :
                    "rm -f -- \"$p\"");
            return MutateAsync(delete, cancellation, parent, name);
        }

        public async Task<SshQuickDeleteResult> QuickDeleteAsync(string parent, SshRemoteEntry[] selection,
            Action<SshQuickDeleteResult> staged, CancellationToken cancellation)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in selection)
            {
                CheckEntryName(item.Name);
                if (!names.Add(item.Name)) throw new IOException("同一个项目不能重复删除。");
            }
            if (names.Count == 0) return new SshQuickDeleteResult();
            string temporary = ".router-delete-" + Guid.NewGuid().ToString("N");
            string location = Child(parent, temporary);
            const string move = CheckMounts +
                "stage=$1; shift; for item do name=${item#?}; p=./$name; dest=$stage/$name; status=ok; " +
                "case \"$name\" in ''|.|..|*/*) exit 1;; esac; " +
                "if [ ! -e \"$p\" ] && [ ! -L \"$p\" ]; then status=changed; " +
                "elif [ \"${item#d}\" != \"$item\" ]; then " +
                "if [ ! -d \"$p\" ] || [ -L \"$p\" ]; then status=changed; fi; " +
                "elif [ -d \"$p\" ] && [ ! -L \"$p\" ]; then status=changed; fi; " +
                "if [ \"$status\" = ok ] && [ ! -L \"$p\" ] && ! rfi_unmounted \"${PWD%/}/$name\"; then status=mounted; fi; " +
                "if [ \"$status\" = ok ]; then " +
                "if ! mv -nT \"$p\" \"$dest\" || [ -e \"$p\" ] || [ -L \"$p\" ]; then status=failed; fi; fi; " +
                "printf '%s\\000%s\\000' \"$name\" \"$status\"; done";
            string stage = EnterPhysicalDirectory +
                "if ! command -v awk >/dev/null || [ ! -r /proc/self/mountinfo ]; then " +
                "printf '%s\\n' '远端无法检查挂载点，请使用普通删除。' >&2; exit 1; fi; " +
                "stage=./$2; mkdir -m 700 \"$stage\" || exit; " +
                "xargs -0 -r sh -c " + ShellQuote(move) + " router-delete \"$stage\"";
            try
            {
                SshQuickDeleteResult result;
                byte[] payload = Encoding.UTF8.GetBytes(String.Concat(selection.Select(item =>
                    (item.IsDirectory && !item.IsLink ? "d" : "f") + item.Name + "\0")));
                using (var input = new MemoryStream(payload))
                using (var response = new MemoryStream())
                using (var ssh = new SshSession(target, directory, sessionHostKeys))
                {
                    await ssh.RunFileAsync(Command(stage, parent, temporary), input, response, 8 * 1024 * 1024,
                        null, prompt, cancellation);
                    result = ReadQuickDeleteResult(response.ToArray(), names);
                }
                cancellation.ThrowIfCancellationRequested();
                staged(result);
                const string purge = EnterPhysicalDirectory + CheckMounts +
                    "stage=./$2; [ -d \"$stage\" ] && [ ! -L \"$stage\" ] && rfi_unmounted \"${PWD%/}/$2\" || exit 1; " +
                    "rm -rf -- \"$stage\"";
                await MutateAsync(purge, cancellation, parent, temporary);
                return result;
            }
            catch (OperationCanceledException)
            {
                throw new IOException("快速删除已中断。若仍有暂存项，可在远端查看 " + location);
            }
            catch (IOException error)
            {
                throw new IOException("快速删除未完成。若仍有暂存项，可在远端查看 " + location + "\n" + error.Message, error);
            }
        }

        private static SshQuickDeleteResult ReadQuickDeleteResult(byte[] data, HashSet<string> expected)
        {
            var fields = Encoding.UTF8.GetString(data).Split('\0');
            if (fields.Length != expected.Count * 2 + 1 || fields[fields.Length - 1].Length != 0)
                throw new IOException("远端返回的删除结果不完整。");
            var result = new SshQuickDeleteResult();
            for (int i = 0; i < fields.Length - 1; i += 2)
            {
                string name = fields[i];
                if (!expected.Remove(name)) throw new IOException("远端返回了意外的项目名称。");
                switch (fields[i + 1])
                {
                    case "ok": result.Staged.Add(name); break;
                    case "changed": result.Failed.Add(name, "项目已变化，请刷新后重试"); break;
                    case "mounted": result.Failed.Add(name, "目录是挂载点或包含挂载点"); break;
                    default: result.Failed.Add(name, "无法移入暂存目录"); break;
                }
            }
            return result;
        }

        internal async Task<string> RunMaintenanceAsync(string script, CancellationToken cancellation, params string[] args)
        {
            // Dropbear limits the SSH command string. Send scripts over the file channel's stdin.
            string command = "sh -s -- " + String.Join(" ", args.Select(ShellQuote));
            using (var input = new MemoryStream(Encoding.UTF8.GetBytes(script)))
            using (var output = new MemoryStream())
            using (var ssh = new SshSession(target, directory, sessionHostKeys))
            {
                await ssh.RunFileAsync(command, input, output, 65536, null, prompt, cancellation);
                return Encoding.UTF8.GetString(output.ToArray());
            }
        }

        private async Task MutateAsync(string script, CancellationToken cancellation, params string[] args)
        {
            using (var ssh = new SshSession(target, directory, sessionHostKeys))
                await ssh.RunFileAsync(Command(script, args), null, Stream.Null, 4096, null, prompt, cancellation);
        }

        private static void CheckEntryName(string name)
        {
            if (String.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOfAny(new[] { '/', '\0' }) >= 0)
                throw new IOException("请选择当前文件夹下的一个有效项目。");
        }

        public static string Child(string parent, string name) { return parent.TrimEnd('/') + "/" + name; }

        private static string Command(string script, params string[] args)
        {
            return "sh -c " + ShellQuote(script) + " router-files " + String.Join(" ", args.Select(ShellQuote));
        }

        private static string ShellQuote(string value) { return "'" + value.Replace("'", "'\"'\"'") + "'"; }
    }

    internal sealed class SshFileSnapshot
    {
        public readonly string Stamp;
        public readonly bool Writable;
        public readonly byte[] Content;
        public string Hash { get { return Digest(Content); } }

        public SshFileSnapshot(string stamp, bool writable, byte[] content)
        {
            Stamp = stamp;
            Writable = writable;
            Content = content;
        }

        public static string Digest(byte[] data)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }
    }
}
