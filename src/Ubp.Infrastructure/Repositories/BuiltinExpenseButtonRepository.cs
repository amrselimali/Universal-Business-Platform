using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IBuiltinExpenseButtonRepository
{
    Task<IReadOnlyList<BuiltinButtonDefinition>> ListAsync(CancellationToken ct = default);
    Task SaveAsync(BuiltinButtonDefinition definition, CancellationToken ct = default);
}

public sealed class BuiltinExpenseButtonRepository : IBuiltinExpenseButtonRepository
{
    private readonly IDbConnectionFactory _factory;
    public BuiltinExpenseButtonRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<IReadOnlyList<BuiltinButtonDefinition>> ListAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var definitions = (await connection.QueryAsync<BuiltinButtonDefinition>(
            new CommandDefinition("""
                SELECT button_key AS ButtonKey, show_in_screen AS ShowInScreen,
                       custom_name AS CustomName, sort_order AS SortOrder
                FROM builtin_expense_button_definitions
                """, cancellationToken: ct))).ToList();
        var cells = (await connection.QueryAsync<BuiltinButtonCell>(
            new CommandDefinition("""
                SELECT button_key AS ButtonKey, cell_key AS CellKey,
                       show_cell AS Show, default_value AS DefaultValue, label AS Label
                FROM builtin_expense_button_cells
                """, cancellationToken: ct))).ToList();
        foreach (var definition in definitions)
            definition.Cells = cells.Where(c => c.ButtonKey == definition.ButtonKey).ToList();
        return definitions;
    }

    public async Task SaveAsync(BuiltinButtonDefinition definition,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO builtin_expense_button_definitions
                (button_key, show_in_screen, custom_name, sort_order, updated_at)
            VALUES (@ButtonKey, @ShowInScreen, @CustomName, @SortOrder, now())
            ON CONFLICT (button_key) DO UPDATE SET
                show_in_screen = EXCLUDED.show_in_screen,
                custom_name = EXCLUDED.custom_name,
                sort_order = EXCLUDED.sort_order, updated_at = now()
            """, definition, cancellationToken: ct));
        foreach (var cell in definition.Cells)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO builtin_expense_button_cells
                    (button_key, cell_key, show_cell, default_value, label)
                VALUES (@ButtonKey, @CellKey, @Show, @DefaultValue, @Label)
                ON CONFLICT (button_key, cell_key) DO UPDATE SET
                    show_cell = EXCLUDED.show_cell,
                    default_value = EXCLUDED.default_value, label = EXCLUDED.label
                """, cell, cancellationToken: ct));
    }
}
