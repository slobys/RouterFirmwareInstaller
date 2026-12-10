using System;
using System.IO;
using System.IO.Pipes;
using System.Text;

internal static class SshAskpass
{
    private static int Main(string[] args)
    {
        string name = Environment.GetEnvironmentVariable("ROUTER_FIRMWARE_SSH_PIPE");
        if (String.IsNullOrEmpty(name) || args.Length != 1 || args[0].Length > 4096) return 1;
        try
        {
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut))
            {
                pipe.Connect(3000);
                var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
                writer.Write(args[0]);
                writer.Flush();
                var reader = new BinaryReader(pipe, Encoding.UTF8, true);
                if (!reader.ReadBoolean()) return 1;
                var reply = Encoding.UTF8.GetBytes(reader.ReadString() + "\n");
                using (var output = Console.OpenStandardOutput()) output.Write(reply, 0, reply.Length);
                Array.Clear(reply, 0, reply.Length);
                return 0;
            }
        }
        catch (IOException) { return 1; }
        catch (TimeoutException) { return 1; }
        catch (UnauthorizedAccessException) { return 1; }
    }
}
