using System.Diagnostics;
using System.Text;

namespace LocalPilot.Acp.Hosting;

/// <summary>How to start the agent: <c>node &lt;cli.js&gt; --acp [extra args]</c> in a folder.</summary>
public sealed record AgentLaunch(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string, string?>? Environment = null)
{
    /// <summary>The bundled CLI: <paramref name="cliJs"/> run by <paramref name="node"/> with <c>--acp</c> and the user's extra arguments.</summary>
    public static AgentLaunch ForCli(string node, string cliJs, string workingDirectory, string? extraArgs = null, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var args = new List<string> { cliJs, "--acp" };
        args.AddRange(CommandLine.Split(extraArgs));
        return new AgentLaunch(node, args, workingDirectory, environment);
    }

    public override string ToString() => $"{this.FileName} {string.Join(' ', this.Arguments.Select(CommandLine.Quote))} (in {this.WorkingDirectory})";
}

/// <summary>The agent's process: stdio for the protocol, stderr kept as a tail for error reports.</summary>
public sealed class AgentProcess : IAsyncDisposable
{
    private const int TailLines = 60;
    private readonly Process process;
    private readonly LinkedList<string> tail = new();
    private readonly object gate = new();

    private AgentProcess(Process process)
    {
        this.process = process;
    }

    /// <summary>A line the agent wrote to stderr (its log).</summary>
    public event Action<string>? StderrLine;

    /// <summary>The process exited (with its exit code).</summary>
    public event Action<int>? Exited;

    public Stream FromAgent => this.process.StandardOutput.BaseStream;

    public Stream ToAgent => this.process.StandardInput.BaseStream;

    public int ProcessId => this.process.Id;

    public bool HasExited
    {
        get
        {
            try
            {
                return this.process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    /// <summary>The last lines of stderr.</summary>
    public string StderrTail
    {
        get
        {
            lock (this.gate)
            {
                return string.Join(Environment.NewLine, this.tail);
            }
        }
    }

    public static AgentProcess Start(AgentLaunch launch)
    {
        var psi = new ProcessStartInfo(launch.FileName)
        {
            WorkingDirectory = launch.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in launch.Arguments)
        {
            psi.ArgumentList.Add(a);
        }

        // The protocol is the only thing on stdout; no colors or prompts in the agent's log.
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["FORCE_COLOR"] = "0";
        if (launch.Environment is not null)
        {
            foreach (var (k, v) in launch.Environment)
            {
                if (v is null)
                {
                    psi.Environment.Remove(k);
                }
                else
                {
                    psi.Environment[k] = v;
                }
            }
        }

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var agent = new AgentProcess(p);
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (agent.gate)
            {
                agent.tail.AddLast(e.Data);
                while (agent.tail.Count > TailLines)
                {
                    agent.tail.RemoveFirst();
                }
            }

            agent.StderrLine?.Invoke(e.Data);
        };
        p.Exited += (_, _) =>
        {
            int code;
            try
            {
                code = p.ExitCode;
            }
            catch (InvalidOperationException)
            {
                code = -1;
            }

            agent.Exited?.Invoke(code);
        };
        if (!p.Start())
        {
            throw new InvalidOperationException($"Could not start {launch.FileName}.");
        }

        p.BeginErrorReadLine();
        return agent;
    }

    /// <summary>Closes stdin (the agent stops on its own), then kills the process tree if it is still running.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!this.HasExited)
            {
                this.process.StandardInput.Close();
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await this.process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    this.process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
        finally
        {
            this.process.Dispose();
        }
    }
}

/// <summary>Splits and quotes command lines the way the settings page shows them.</summary>
public static class CommandLine
{
    /// <summary>Splits <c>-m "ollama/qwen3:8b" --no-mcp</c> into arguments (double or single quotes group; backslash escapes a quote).</summary>
    public static IReadOnlyList<string> Split(string? line)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(line))
        {
            return args;
        }

        var cur = new StringBuilder();
        bool any = false;
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length && (line[i + 1] == '"' || line[i + 1] == '\''))
            {
                cur.Append(line[++i]);
                any = true;
            }
            else if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    cur.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                any = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (any)
                {
                    args.Add(cur.ToString());
                    cur.Clear();
                    any = false;
                }
            }
            else
            {
                cur.Append(c);
                any = true;
            }
        }

        if (any)
        {
            args.Add(cur.ToString());
        }

        return args;
    }

    public static string Quote(string arg) => arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"') ? arg : $"\"{arg.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
}
