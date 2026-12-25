using Synapse.Core;

namespace Synapse.Adapters;

public sealed record ModelPricingEntry(
    string Harness,
    string ModelId,
    string RateOrPrice,
    string SourceLabel,
    string StatusNote);

/// <summary>
/// Honest, evidence-backed model consumption rate & quota reference catalog.
/// Every row cites its exact source (官方API / 实测ACP元数据 / 未知) — NEVER fabricates fake balances!
/// </summary>
public static class PricingCatalog
{
    public static IReadOnlyList<ModelPricingEntry> GetAll() =>
    [
        new("Codex", "gpt-6.2-sol", "按 ChatGPT Plus 5h/7d 窗口扣减", "官方 API (rateLimits)", "已实测：低推理(low)快速评审约消耗 5h 窗口 ~1%"),
        new("Codex", "gpt-6.3-astra", "按 ChatGPT Plus 5h/7d 窗口扣减", "官方 API (rateLimits)", "旗舰模型（默认 isDefault=true）"),
        new("WorkBuddy", "hy4.1-flash", "x0.00 credits（免费）", "实测 ACP 元数据", "适合日常讨论、代码初审与大段只读分析"),
        new("WorkBuddy", "kimi-k3.2-flash", "x0.10 credits / 轮倍率", "实测 ACP 元数据", "主力协作与独立验收模型，1M 上下文"),
        new("WorkBuddy", "deepseek-v4.1-flash", "x0.11 credits / 轮倍率", "实测 ACP 元数据", "高性价比编码与复核模型"),
        new("WorkBuddy", "hy4std", "x0.29 credits / 轮倍率", "实测 ACP 元数据", "960K 上下文"),
        new("WorkBuddy", "minimax-m4", "x0.35 credits / 轮倍率", "实测 ACP 元数据", "1M 上下文"),
        new("WorkBuddy", "qwen4-max", "x0.53 credits / 轮倍率", "实测 ACP 元数据", "1M 上下文"),
        new("WorkBuddy", "glm-5.4", "x0.69 credits / 轮倍率", "实测 ACP 元数据", "1M 上下文"),
        new("DSH", "[\"deepseek-account\",\"deepseek-flash\"]", "按 DeepSeek 账户余额计费", "实测 ACP 返回", "当前实测提示 Insufficient Balance（余额不足）"),
        new("DSH", "[\"deepseek-official\",\"deepseek-v4-flash\"]", "按 DeepSeek API Key 计费", "实测 ACP 返回", "当前默认 API Key ****ZsPw 失效 (401)"),
        new("TRAE", "DeepSeek-V4.1-Flash-1214", "0.06x 倍率", "实测 ACP 元数据", "服务端要求会员权益 (code=1005)"),
        new("TRAE", "Seed-Code", "0.06x 倍率", "实测 ACP 元数据", "服务端要求会员权益 (code=1005)"),
        new("TRAE", "GLM-5.3-Flash", "0.08x 倍率", "实测 ACP 元数据", "服务端要求会员权益 (code=1005)"),
        new("TRAE", "Kimi-K3.2-Flash", "0.13x 倍率", "实测 ACP 元数据", "服务端要求会员权益 (code=1005)"),
        new("豆包桌面版", "desktop", "未知（无公开本地接口）", "未知", "消费级桌面权益与火山方舟 API 计费分离")
    ];
}
