namespace TraeTool.Services.Gateway;

/// <summary>
/// cloud_agent 传输形态的进程级状态：上游一旦要求加密，本进程后续请求直接走加密通道。
/// 本状态只升不降，需人工或进程重启复位。
/// </summary>
public static class TraeAgentMode
{
    private static int _encryptionRequired;

    /// <summary>上游是否已要求加密（进程级）。</summary>
    public static bool EncryptionRequired => Volatile.Read(ref _encryptionRequired) != 0;

    public static void SetEncryptionRequired(bool required)
        => Volatile.Write(ref _encryptionRequired, required ? 1 : 0);

    /// <summary>复位为明文优先（仅测试与显式重置使用）。</summary>
    public static void Reset() => SetEncryptionRequired(false);
}
