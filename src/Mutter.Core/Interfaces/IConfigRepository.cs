using Mutter.Core.Models;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Interfaces;

public interface IConfigRepository
{
    Task<AiConfig?> GetAiConfigAsync(CancellationToken ct = default);
    Task<GroupConfig?> GetGroupConfigAsync(string groupId, CancellationToken ct = default);
    Task SaveAiConfigAsync(AiConfig config, CancellationToken ct = default);
    Task SaveGroupConfigAsync(GroupConfig config, CancellationToken ct = default);
    Task<GroupConfig> UpdateGroupConfigAsync(string groupId, Action<GroupConfig> update, CancellationToken ct = default);
    Task<List<GroupConfig>> GetAllGroupConfigsAsync(CancellationToken ct = default);

    /// <summary>择机发言全局配置。无记录时返回带默认值的实例（Enabled=false），调用方不必判空。</summary>
    Task<ProactiveChatConfig> GetProactiveConfigAsync(CancellationToken ct = default);
    Task SaveProactiveConfigAsync(ProactiveChatConfig config, CancellationToken ct = default);
    /// <summary>保存决策模型通路与连接配置；只改这三列，不触碰其他择机参数。</summary>
    Task SaveDecisionModelConfigAsync(string decisionPath, double decisionThreshold, DecisionModelConfig config, CancellationToken ct = default);
    /// <summary>只在探测期间连接未被更改时更新验证时间。</summary>
    Task MarkDecisionModelVerifiedAsync(DecisionModelConfig expected, CancellationToken ct = default);
    Task<bool> IsPrivateChatEnabledAsync(string userId, CancellationToken ct = default);
    Task<bool> IsPrivateChatAdminAsync(string userId, CancellationToken ct = default);
    Task SetPrivateChatEnabledAsync(string userId, bool enabled, CancellationToken ct = default);
    Task AddKnownGroupAsync(string groupOpenId, string? name, CancellationToken ct = default);
    Task UpdateKnownGroupNameAsync(string groupOpenId, string name, CancellationToken ct = default);
    Task AddKnownUserAsync(string userOpenId, string? nickname, CancellationToken ct = default);
    Task RemoveKnownGroupAsync(string groupOpenId, CancellationToken ct = default);
    Task<List<GroupInfo>> GetKnownGroupsAsync(CancellationToken ct = default);
    Task<List<FriendInfo>> GetKnownUsersAsync(CancellationToken ct = default);
    Task<List<AiCharacter>> GetCustomCharactersAsync(CancellationToken ct = default);
    Task SaveCustomCharacterAsync(AiCharacter character, CancellationToken ct = default);
    Task<bool> DeleteCustomCharacterAsync(string name, CancellationToken ct = default);
}
