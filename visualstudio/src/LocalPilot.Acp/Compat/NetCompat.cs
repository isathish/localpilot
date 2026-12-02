using System.Diagnostics;
using System.Text;

namespace LocalPilot.Acp;

/// <summary>
/// The few runtime APIs this assembly needs that differ between .NET 8 (the Visual Studio extension, out of process)
/// and .NET Framework 4.7.2 (the SSMS package, which runs inside SSMS's own process).
/// </summary>
public static class NetCompat
{
    public static bool IsWindows =>
#if NETFRAMEWORK
        Environment.OSVersion.Platform == PlatformID.Win32NT;
#else
        OperatingSystem.IsWindows();
#endif

    public static async Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken)
    {
#if NETFRAMEWORK
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
#else
        return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
#endif
    }

    public static async Task WriteAllTextAsync(string path, string content, Encoding encoding, CancellationToken cancellationToken)
    {
#if NETFRAMEWORK
        cancellationToken.ThrowIfCancellationRequested();
        using var writer = new StreamWriter(path, append: false, encoding);
        await writer.WriteAsync(content).ConfigureAwait(false);
#else
        await File.WriteAllTextAsync(path, content, encoding, cancellationToken).ConfigureAwait(false);
#endif
    }

    /// <summary>Kills a process and its children (the CLI starts tools and MCP servers of its own).</summary>
    public static void KillTree(Process process)
    {
#if NETFRAMEWORK
        try
        {
            using var taskkill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/T /F /PID {process.Id}") { UseShellExecute = false, CreateNoWindow = true });
            if (taskkill is not null && taskkill.WaitForExit(5_000) && process.HasExited)
            {
                return;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No taskkill: kill the process itself below.
        }

        process.Kill();
#else
        process.Kill(entireProcessTree: true);
#endif
    }

    /// <summary>Sets the arguments of <paramref name="psi"/> so the program receives exactly <paramref name="args"/>.</summary>
    public static void SetArguments(ProcessStartInfo psi, IEnumerable<string> args)
    {
#if NETFRAMEWORK
        psi.Arguments = string.Join(" ", args.Select(WindowsArgument));
#else
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
#endif
    }

    /// <summary>
    /// Quotes one argument for a Windows command line so CommandLineToArgvW (and Node.js) read it back unchanged:
    /// backslashes are only special before a double quote.
    /// </summary>
    public static string WindowsArgument(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return arg;
        }

        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
            }
            else
            {
                sb.Append('\\', backslashes);
            }

            backslashes = 0;
            sb.Append(c);
        }

        sb.Append('\\', backslashes * 2);
        return sb.Append('"').ToString();
    }
}

#if NETFRAMEWORK
/// <summary>.NET Core string and stream overloads, for the .NET Framework build.</summary>
internal static class NetFrameworkPolyfills
{
    public static bool Contains(this string s, string value, StringComparison comparison) => s.IndexOf(value, comparison) >= 0;

    public static bool Contains(this string s, char value) => s.IndexOf(value) >= 0;

    public static bool Contains(this string s, char value, StringComparison comparison) => s.IndexOf(value.ToString(), comparison) >= 0;

    public static bool StartsWith(this string s, char value) => s.Length > 0 && s[0] == value;

    public static bool EndsWith(this string s, char value) => s.Length > 0 && s[s.Length - 1] == value;

    public static string[] Split(this string s, char separator, int count) => s.Split([separator], count);

    public static string[] Split(this string s, char separator, StringSplitOptions options) => s.Split([separator], options);

    public static string Replace(this string s, string oldValue, string? newValue, StringComparison comparison)
    {
        if (comparison == StringComparison.Ordinal)
        {
            return s.Replace(oldValue, newValue);
        }

        var sb = new StringBuilder();
        int at = 0;
        int found;
        while ((found = s.IndexOf(oldValue, at, comparison)) >= 0)
        {
            sb.Append(s, at, found - at).Append(newValue);
            at = found + oldValue.Length;
        }

        return sb.Append(s, at, s.Length - at).ToString();
    }

    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
    {
        key = pair.Key;
        value = pair.Value;
    }

    public static TValue? GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> d, TKey key) =>
        d.TryGetValue(key, out var v) ? v : default;

    public static Task<int> ReadAsync(this Stream stream, byte[] buffer, CancellationToken cancellationToken) =>
        stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);

    public static Task WriteAsync(this Stream stream, byte[] buffer) => stream.WriteAsync(buffer, 0, buffer.Length);

    /// <summary>
    /// .NET Framework cannot cancel a pending read, so cancelling stops the wait instead (the abandoned read ends when the
    /// agent's stdout closes). Without this, disposing the connection would wait for the agent to exit, which only happens
    /// after the connection is disposed.
    /// </summary>
    public static async Task<string?> ReadLineAsync(this TextReader reader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = reader.ReadLineAsync();
        if (!cancellationToken.CanBeCanceled)
        {
            return await read.ConfigureAwait(false);
        }

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
        {
            if (await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false) != read)
            {
                _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                throw new OperationCanceledException(cancellationToken);
            }
        }

        return await read.ConfigureAwait(false);
    }

    public static Task WaitForExitAsync(this Process process, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => done.TrySetResult(true);
        if (process.HasExited)
        {
            done.TrySetResult(true);
        }

        var reg = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
        return done.Task.ContinueWith(
            t =>
            {
                reg.Dispose();
                return t;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default).Unwrap();
    }
}
#endif
