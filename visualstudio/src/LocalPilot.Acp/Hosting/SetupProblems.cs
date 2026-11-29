namespace LocalPilot.Acp.Hosting;

public enum SetupProblemKind
{
    None,

    /// <summary>No usable Node.js: the agent cannot start.</summary>
    NodeMissing,

    /// <summary>The bundled CLI is not in the extension folder.</summary>
    CliMissing,

    /// <summary>The agent started but stopped or did not answer.</summary>
    AgentFailed,

    /// <summary>The model server (Ollama, LM Studio…) did not answer.</summary>
    NoModelServer,

    /// <summary>The agent runs but no provider lists a model.</summary>
    NoModels,
}

/// <summary>A setup problem as the chat's info bar shows it.</summary>
public sealed record SetupProblem(SetupProblemKind Kind, string Title, string Message)
{
    public static readonly SetupProblem None = new(SetupProblemKind.None, string.Empty, string.Empty);
}

/// <summary>Turns the agent's status and errors into the one setup problem the chat shows (pure, unit-tested).</summary>
public static class SetupProblems
{
    private static readonly string[] ServerDown =
    [
        "Could not reach the model server",
        "ECONNREFUSED",
        "fetch failed",
        "connect ETIMEDOUT",
        "ENOTFOUND",
        "socket hang up",
    ];

    public static SetupProblem FromStatus(AgentStatus status, string detail, int modelCount)
    {
        if (status == AgentStatus.Error)
        {
            if (detail.Contains("Node.js", StringComparison.Ordinal) && detail.Contains(NodeLocator.DownloadUrl, StringComparison.Ordinal))
            {
                return new(SetupProblemKind.NodeMissing, "Node.js is needed", FirstLine(detail));
            }

            if (detail.Contains("bundled LocalPilot CLI is missing", StringComparison.Ordinal))
            {
                return new(SetupProblemKind.CliMissing, "The LocalPilot agent is missing", FirstLine(detail));
            }

            return new(SetupProblemKind.AgentFailed, "LocalPilot stopped", FirstLine(detail));
        }

        if (status == AgentStatus.Ready && modelCount == 0)
        {
            return new(SetupProblemKind.NoModels, "No models found", "Start a model server such as Ollama or LM Studio, or add a provider in LocalPilot's settings, then retry.");
        }

        return SetupProblem.None;
    }

    /// <summary>True when an error text says the model server could not be reached.</summary>
    public static bool IsModelServerDown(string? text) =>
        !string.IsNullOrEmpty(text) && ServerDown.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase));

    public static SetupProblem ModelServerDown(string text) =>
        new(SetupProblemKind.NoModelServer, "The model server is not answering", FirstLine(text.Replace("**Error:**", string.Empty, StringComparison.Ordinal).Trim()));

    private static string FirstLine(string text)
    {
        string t = text.Trim();
        int nl = t.IndexOfAny(['\r', '\n']);
        return nl < 0 ? t : t[..nl];
    }
}
