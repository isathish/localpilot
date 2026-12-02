using LocalPilot.Acp.Hosting;

namespace LocalPilot.Acp.Chat;

/// <summary>The buttons the chat's setup bar offers for a problem.</summary>
public sealed record SetupActions(bool GetNode, bool StartOllama, bool OpenSettings, bool Retry, bool Restart, bool Details)
{
    public static readonly SetupActions None = new(false, false, false, false, false, false);

    /// <summary>The fix for each problem, as in the Visual Studio chat.</summary>
    public static SetupActions For(SetupProblemKind kind) => kind switch
    {
        SetupProblemKind.NodeMissing => new(GetNode: true, StartOllama: false, OpenSettings: false, Retry: false, Restart: true, Details: true),
        SetupProblemKind.CliMissing => new(GetNode: false, StartOllama: false, OpenSettings: false, Retry: false, Restart: false, Details: true),
        SetupProblemKind.AgentFailed => new(GetNode: false, StartOllama: false, OpenSettings: true, Retry: false, Restart: true, Details: true),
        SetupProblemKind.NoModelServer or SetupProblemKind.NoModels => new(GetNode: false, StartOllama: true, OpenSettings: true, Retry: true, Restart: false, Details: false),
        _ => None,
    };

    /// <summary>A problem that keeps LocalPilot from running (an error icon), rather than one it can work around (a warning).</summary>
    public static bool IsBlocking(SetupProblemKind kind) => kind is SetupProblemKind.NodeMissing or SetupProblemKind.CliMissing or SetupProblemKind.AgentFailed;

    /// <summary>The Settings section that fixes the problem ("providers" for model problems), or null for the first one.</summary>
    public static string? SettingsSection(SetupProblemKind kind) => kind is SetupProblemKind.NoModelServer or SetupProblemKind.NoModels ? "providers" : null;
}

/// <summary>
/// The chat's setup bar (pure, unit-tested): the one problem to show from the agent's status, a model server that
/// stopped answering mid-chat, and the user closing the bar. A closed bar stays closed until the agent's status
/// changes or a new model server error arrives.
/// </summary>
public sealed class SetupBar
{
    private bool dismissed;
    private AgentStatus? lastStatus;

    public SetupProblem Problem { get; private set; } = SetupProblem.None;

    public bool IsVisible => this.Problem.Kind != SetupProblemKind.None;

    public SetupActions Actions => SetupActions.For(this.Problem.Kind);

    /// <summary>The agent's status changed (or its models did). Returns whether the bar changed.</summary>
    public bool OnStatus(AgentStatus status, string detail, int modelCount)
    {
        var before = this.Problem;
        if (this.lastStatus != status)
        {
            // A new state is worth showing again even if the last bar was closed.
            this.dismissed = false;
            this.lastStatus = status;
        }

        var problem = SetupProblems.FromStatus(status, detail, modelCount);

        // A model server error reported during a turn stays while the agent is ready (its status says nothing about it).
        if (problem.Kind != SetupProblemKind.None || this.Problem.Kind != SetupProblemKind.NoModelServer || status != AgentStatus.Ready)
        {
            this.Apply(problem);
        }

        return before != this.Problem;
    }

    /// <summary>An answer or notice said the model server did not answer: show the bar again.</summary>
    public void OnModelServerDown(string text)
    {
        this.dismissed = false;
        this.Apply(SetupProblems.ModelServerDown(text));
    }

    /// <summary>The bar's close button.</summary>
    public void Dismiss()
    {
        this.dismissed = true;
        this.Problem = SetupProblem.None;
    }

    /// <summary>Retry hides the bar (the retried send reports again if it fails again).</summary>
    public void Clear()
    {
        this.dismissed = false;
        this.Problem = SetupProblem.None;
    }

    private void Apply(SetupProblem problem)
    {
        if (this.dismissed && problem.Kind != SetupProblemKind.None)
        {
            return;
        }

        this.Problem = problem;
    }
}
