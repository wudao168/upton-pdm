using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryValidationPlanRepository
{
    private static readonly ValidationCheckGroup[] DefaultGroups =
    [
        new(new("6c8c3f74-9173-452d-85d5-a79000e61001"), "整体外观", 0, 1),
        new(new("6c8c3f74-9173-452d-85d5-a79000e61002"), "设备安全", 0, 1),
        new(new("6c8c3f74-9173-452d-85d5-a79000e61003"), "装配工艺", 0, 1),
        new(new("6c8c3f74-9173-452d-85d5-a79000e61004"), "测漏", 0, 1),
        new(new("6c8c3f74-9173-452d-85d5-a79000e61005"), "氦检", 0, 1)
    ];

    private readonly Dictionary<Guid, ValidationCheckGroup> groups;

    public Task<ValidationCheckGroup> CreateGroupAsync(Guid groupId, string name, CancellationToken ct)
    {
        lock (gate)
        {
            RequireUniqueGroupName(groupId, name);
            var group = new ValidationCheckGroup(groupId, name, 0, 1);
            groups.Add(groupId, group);
            return Task.FromResult(group);
        }
    }

    public Task<ValidationCheckGroup> UpdateGroupAsync(Guid groupId, string name, long expectedRowVersion, CancellationToken ct)
    {
        lock (gate)
        {
            var current = RequireGroupVersion(groupId, expectedRowVersion);
            RequireUniqueGroupName(groupId, name);
            var group = current with { Name = name, RowVersion = expectedRowVersion + 1 };
            groups[groupId] = group;
            return Task.FromResult(group with { CategoryCount = categories.Values.Count(category => category.GroupId == groupId) });
        }
    }

    public Task DeleteGroupAsync(Guid groupId, long expectedRowVersion, CancellationToken ct)
    {
        lock (gate)
        {
            RequireGroupVersion(groupId, expectedRowVersion);
            if (categories.Values.Any(category => category.GroupId == groupId))
                throw new PdmConflictException("该一级分类下仍有分类，请先调整分类归属。");
            groups.Remove(groupId);
            return Task.CompletedTask;
        }
    }

    private ValidationCheckGroup RequireGroupVersion(Guid groupId, long expectedRowVersion)
    {
        var group = groups.GetValueOrDefault(groupId) ?? throw new PdmNotFoundException("一级分类不存在，请刷新后重试。");
        if (group.RowVersion != expectedRowVersion) throw new PdmConflictException("一级分类已被其他用户修改，请刷新后重试。");
        return group;
    }

    private void RequireUniqueGroupName(Guid groupId, string name)
    {
        if (groups.Values.Any(group => group.Id != groupId && string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new PdmConflictException("已存在同名一级分类。");
    }

    private void RequireExistingCategoryGroup(Guid? groupId)
    {
        if (groupId is Guid id && !groups.ContainsKey(id))
            throw new PdmNotFoundException("所属一级分类不存在，请刷新后重新选择。");
    }
}
