namespace AntigravityAutomation.Models;

/// <summary>
/// Kimi CLI 遇到命令执行打断时的审批选项策略。
/// </summary>
public enum KimiApprovalOption
{
    /// <summary>
    /// 选项 1: Approve once (仅批准本次单条命令)。
    /// </summary>
    ApproveOnce = 1,

    /// <summary>
    /// 选项 2: Approve for this session (当前会话一直批准，推荐用于无人值守与连续自动化)。
    /// </summary>
    ApproveForSession = 2
}
