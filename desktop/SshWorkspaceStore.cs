using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class SshProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Host { get; set; }
        public int Port { get; set; }
        public string User { get; set; }
        public string Identity { get; set; }
        public bool Remember { get; set; }
        public string PasswordCipher { get; set; }

        public SshTarget Target() { return SshTarget.Parse(Host, Port.ToString(), User, Identity); }

        private byte[] PasswordContext()
        {
            return Encoding.UTF8.GetBytes("RouterFirmwareInstaller.Ssh/" + Id + "/" + Target().Display);
        }

        public SecureString ReadPassword()
        {
            if (!Remember || String.IsNullOrEmpty(PasswordCipher)) return null;
            byte[] bytes = null;
            char[] chars = null;
            try
            {
                bytes = ProtectedData.Unprotect(Convert.FromBase64String(PasswordCipher), PasswordContext(), DataProtectionScope.CurrentUser);
                chars = Encoding.UTF8.GetChars(bytes);
                var result = new SecureString();
                foreach (char entry in chars) result.AppendChar(entry);
                return result;
            }
            catch (CryptographicException) { return null; }
            catch (FormatException) { return null; }
            finally
            {
                if (bytes != null) Array.Clear(bytes, 0, bytes.Length);
                if (chars != null) Array.Clear(chars, 0, chars.Length);
            }
        }

        public void SavePassword(SecureString password)
        {
            var bytes = Encoding.UTF8.GetBytes(SshSecret.Read(password));
            try { PasswordCipher = Convert.ToBase64String(ProtectedData.Protect(bytes, PasswordContext(), DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
    }

    internal static class SshSecret
    {
        public static string Read(SecureString password)
        {
            if (password == null) return null;
            IntPtr secret = Marshal.SecureStringToBSTR(password);
            try { return Marshal.PtrToStringBSTR(secret); }
            finally { Marshal.ZeroFreeBSTR(secret); }
        }
    }

    internal sealed class SshFavorite
    {
        public string Name { get; set; }
        public string Text { get; set; }
    }

    internal sealed class SshCommandFolder
    {
        public string Name { get; set; }
        public List<SshFavorite> Commands { get; set; }
    }

    internal sealed class SshWorkspaceData
    {
        public List<SshProfile> Devices { get; set; }
        public List<SshCommandFolder> Folders { get; set; }
        public string ImportId { get; set; }
        public InstallerLayout.PortablePreferences ImportedPreferences { get; set; }
    }

    internal sealed class SshWorkspaceStore
    {
        private readonly string path;
        private readonly string mutexName;
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        public SshWorkspaceData Data { get; private set; }
        public string LoadError { get; private set; }
        private string snapshot;

        public SshWorkspaceStore(string directory = null)
        {
            path = Path.Combine(directory ?? SshSession.StoragePath, "workspace.json");
            using (var sha = SHA256.Create())
                mutexName = @"Local\RouterFirmwareInstaller.Ssh." +
                    BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()))).Replace("-", "");
            if (File.Exists(path))
            {
                try
                {
                    if (new FileInfo(path).Length > serializer.MaxJsonLength) throw new InvalidDataException();
                    snapshot = File.ReadAllText(path, Encoding.UTF8);
                    Data = serializer.Deserialize<SshWorkspaceData>(snapshot);
                    if (Data == null || Data.Devices == null || Data.Folders == null) throw new InvalidDataException();
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var profile in Data.Devices)
                    {
                        Guid id;
                        if (profile == null || String.IsNullOrWhiteSpace(profile.Name) || !Guid.TryParseExact(profile.Id, "N", out id) ||
                            !ids.Add(profile.Id) || profile.Host == null || profile.User == null) throw new InvalidDataException();
                        profile.Target();
                    }
                    if (Data.Folders.Any(folder => folder == null || String.IsNullOrWhiteSpace(folder.Name) || folder.Commands == null ||
                        folder.Commands.Any(item => item == null || item.Name == null || item.Text == null)))
                        throw new InvalidDataException();
                    return;
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidDataException || error is ArgumentException ||
                        error is InvalidOperationException || error is FormatException || error is UnauthorizedAccessException)) throw;
                    LoadError = "SSH 配置读取失败。原配置已保留，本次更改只在当前窗口有效。";
                }
            }
            Data = new SshWorkspaceData
            {
                Devices = new List<SshProfile>(),
                Folders = new List<SshCommandFolder> {
                    new SshCommandFolder { Name = "常用检查", Commands = new List<SshFavorite> {
                        new SshFavorite { Name = "查看 IP", Text = "ip -4 addr" },
                        new SshFavorite { Name = "磁盘空间", Text = "df -h" },
                        new SshFavorite { Name = "系统日志", Text = "logread | tail -n 50" }
                    } }
                }
            };
        }

        public void Save() { SaveCandidate(Data); }

        // Keep devices, folders and pending layout preferences in the same atomic replacement.
        public void SaveCandidate(SshWorkspaceData candidate)
        {
            if (LoadError != null) throw new IOException(LoadError);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var mutex = new Mutex(false, mutexName))
            {
                bool locked;
                try { locked = mutex.WaitOne(1000); }
                catch (AbandonedMutexException) { locked = true; }
                if (!locked) throw new IOException("另一个客户端正在保存配置。");
                string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    bool existed = File.Exists(path);
                    if (existed != (snapshot != null) || (existed && File.ReadAllText(path, Encoding.UTF8) != snapshot))
                        throw new IOException("另一个客户端更改了配置，重新打开客户端可载入新配置。");
                    string updated = serializer.Serialize(candidate);
                    if (Encoding.UTF8.GetByteCount(updated) > serializer.MaxJsonLength)
                        throw new IOException("SSH 配置超过可保存的大小。");
                    File.WriteAllText(staged, updated, new UTF8Encoding(false));
                    if (existed) File.Replace(staged, path, null);
                    else File.Move(staged, path);
                    snapshot = updated;
                    Data = candidate;
                }
                finally
                {
                    mutex.ReleaseMutex();
                    try { File.Delete(staged); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
