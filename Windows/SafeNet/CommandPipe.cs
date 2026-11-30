using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SafeNet;

internal sealed record CommandReply(int Code, string Text);

internal static class CommandPipe
{
    internal static string DefaultDirectory => Path.GetFullPath(
        Environment.GetEnvironmentVariable("SAFENET_CONFIG_DIR") is { Length: > 0 } path ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeNet"));

    internal static string NameFor(string directory)
    {
        using var process = Process.GetCurrentProcess();
        int session = OperatingSystem.IsWindows() ? process.SessionId : 0;
        return $"SafeNet-{session}-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory).ToUpperInvariant())))[..20];
    }

    internal static async Task ListenAsync(string name, Func<string[], Task<CommandReply>> handle, CancellationToken stopped)
    {
        while (!stopped.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stopped).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var args = JsonSerializer.Deserialize<string[]>(await ReadAsync(server, 4096, deadline.Token).ConfigureAwait(false));
                var reply = args is { Length: > 0 and < 16 } && args.All(arg => arg is not null)
                    ? await handle(args).ConfigureAwait(false)
                    : new CommandReply(2, "Неизвестная команда.");
                await WriteAsync(server, reply, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or JsonException
                                          or UnauthorizedAccessException)
            {
                if (!stopped.IsCancellationRequested)
                    await Task.WhenAny(Task.Delay(250, stopped)).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<CommandReply> SendAsync(string name, string[] args)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await WriteAsync(pipe, args, deadline.Token).ConfigureAwait(false);
            var payload = await ReadAsync(pipe, 65_536, deadline.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<CommandReply>(payload) ?? new CommandReply(3, "Пустой ответ SafeNet.");
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or JsonException
                                      or UnauthorizedAccessException)
        {
            return new CommandReply(3, "SafeNet не отвечает. Сначала откройте приложение.");
        }
    }

    private static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] line = new byte[payload.Length + 1];
        payload.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        await stream.WriteAsync(line, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int maximumBytes, CancellationToken token)
    {
        var buffer = new byte[1024];
        using var line = new MemoryStream();
        while (true)
        {
            int count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            int end = Array.IndexOf(buffer, (byte)'\n', 0, count);
            int length = end >= 0 ? end : count;
            if (count == 0 || line.Length + length > maximumBytes)
                throw new IOException("Incomplete or oversized SafeNet command.");

            line.Write(buffer, 0, length);
            if (end >= 0)
                return line.ToArray();
        }
    }
}
