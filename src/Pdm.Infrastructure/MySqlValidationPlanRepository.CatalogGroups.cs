using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlValidationPlanRepository
{
    private string GroupTable => $"{tablePrefix}validation_check_category_group";

    private string GroupSelect =>
        $"SELECT g.id Id,g.name Name,(SELECT COUNT(*) FROM {tablePrefix}validation_check_category c WHERE c.group_id=g.id) CategoryCount,g.row_version RowVersion FROM {GroupTable} g";

    public async Task<ValidationCheckGroup> CreateGroupAsync(Guid groupId, string name, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"INSERT INTO {GroupTable}(id,name,row_version) VALUES(@Id,@Name,1)", new { Id = groupId, Name = name }, cancellationToken: ct));
        }
        catch (MySqlException error) when (error.Number == 1062)
        {
            throw new PdmConflictException("已存在同名一级分类。");
        }
        return new(groupId, name, 0, 1);
    }

    public async Task<ValidationCheckGroup> UpdateGroupAsync(Guid groupId, string name, long expectedRowVersion, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var parameters = new { Id = groupId, Name = name, Version = expectedRowVersion };
        int affected;
        try
        {
            affected = await connection.ExecuteAsync(new CommandDefinition(
                $"UPDATE {GroupTable} SET name=@Name,row_version=row_version+1 WHERE id=@Id AND row_version=@Version",
                parameters, cancellationToken: ct));
        }
        catch (MySqlException error) when (error.Number == 1062)
        {
            throw new PdmConflictException("已存在同名一级分类。");
        }
        var current = await connection.QuerySingleOrDefaultAsync<ValidationCheckGroup>(new CommandDefinition(
            GroupSelect + " WHERE g.id=@Id", parameters, cancellationToken: ct))
            ?? throw new PdmNotFoundException("一级分类不存在，请刷新后重试。");
        if (affected == 0) throw new PdmConflictException("一级分类已被其他用户修改，请刷新后重试。");
        return current;
    }

    public async Task DeleteGroupAsync(Guid groupId, long expectedRowVersion, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var parameters = new { Id = groupId, Version = expectedRowVersion };
        try
        {
            if (await connection.ExecuteAsync(new CommandDefinition(
                $"DELETE FROM {GroupTable} WHERE id=@Id AND row_version=@Version", parameters, cancellationToken: ct)) == 1)
                return;
        }
        catch (MySqlException error) when (error.Number == 1451)
        {
            throw new PdmConflictException("该一级分类下仍有分类，请先调整分类归属。");
        }
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT EXISTS(SELECT 1 FROM {GroupTable} WHERE id=@Id)", parameters, cancellationToken: ct)) == 0)
            throw new PdmNotFoundException("一级分类不存在，请刷新后重试。");
        throw new PdmConflictException("一级分类已被其他用户修改，请刷新后重试。");
    }

    private static async Task<int> WriteCatalogCategoryAsync(MySqlConnection connection, string sql, object parameters, CancellationToken ct)
    {
        try
        {
            return await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
        }
        catch (MySqlException error) when (error.Number == 1452)
        {
            throw new PdmNotFoundException("所属一级分类不存在，请刷新后重新选择。");
        }
    }
}
