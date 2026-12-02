namespace LocalPilot.Ssms;

/// <summary>The GUIDs and command ids of LocalPilotSsms.vsct (keep the two in sync).</summary>
internal static class PackageIds
{
    public const string PackageGuidString = "ef9d29fa-182d-4a70-8c5c-689815726a30";
    public const string CommandSetGuidString = "81c0f5d0-2a57-4dab-891a-c146b0861e28";
    public const string ChatWindowGuidString = "8f620353-d640-42f4-bfbe-49ea3228c618";

    public static readonly Guid CommandSet = new(CommandSetGuidString);

    public const int ShowChat = 0x0100;
    public const int ExplainQuery = 0x0101;
    public const int AddQueryToChat = 0x0102;
    public const int ShowChatTools = 0x0103;

    // Native integration (Native/SsmsNative.cs): the LocalPilot toolbar, the Error List and the Tools menu.
    public const int AgentStatus = 0x0110;
    public const int FixErrors = 0x0111;
    public const int ShowOutput = 0x0112;
    public const int WhatsNew = 0x0113;
    public const int OpenOptions = 0x0114;
    public const int NewChat = 0x0115;
    public const int StopTurn = 0x0116;
}
