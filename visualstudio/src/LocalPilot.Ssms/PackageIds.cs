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

    // Chat and Settings commands (0x0200 range; the SQL commands use their own range).
    public const string SettingsWindowGuidString = "ab3625b8-23b7-4006-a547-c2723a8a03a3";

    public const int ShowSettings = 0x0200;
    public const int NewChat = 0x0201;
    public const int StopChat = 0x0202;
    public const int RestartAgent = 0x0203;

    // The "LocalPilot SQL" menu (Sql/SqlCommands.cs).
    public const int WriteSql = 0x0110;
    public const int OptimizeQuery = 0x0111;
    public const int ExplainPlan = 0x0112;
    public const int ExplainError = 0x0113;
    public const int FormatSql = 0x0114;
    public const int DatabaseObject = 0x0115;

    // Native integration (Native/SsmsNative.cs): the LocalPilot toolbar, the Error List and the Tools menu. The toolbar's
    // New Chat and Stop reuse the chat commands above (NewChat, StopChat).
    public const int AgentStatus = 0x0300;
    public const int FixErrors = 0x0301;
    public const int ShowOutput = 0x0302;
    public const int WhatsNew = 0x0303;
    public const int OpenOptions = 0x0304;

    // Window > Move LocalPilot Chat To (Chat/SsmsChatLayout.cs).
    public const int MoveChatDocked = 0x0400;
    public const int MoveChatBottom = 0x0401;
    public const int MoveChatDocument = 0x0402;
    public const int MoveChatFloating = 0x0403;
    public const int ResetChatPosition = 0x0404;
}
