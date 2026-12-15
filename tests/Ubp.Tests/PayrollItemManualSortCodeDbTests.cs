using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0293 — حفظ الكود اليدوي لترتيب أعمدة الكشوف لا يمسّ الحساب المربوط ولا
/// الطبيعة: الحفظ المخصص يحدّث عموداً واحداً، وتعديل الطبيعة/الحساب يبقى
/// كما هو، وبنود الخصم تحتفظ بحسابها.
/// </summary>
public sealed class PayrollItemManualSortCodeDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollItemManualSortCodeDbTests(TestDb db) => _db = db;

    private PayrollConfigurationRepository Repo() => new(_db.Factory);

    private async Task<Guid> AccountAsync(string code)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO accounts (id, code, name_ar, path, level, is_group, account_type)
            VALUES (@id, @code, @name, '/' || @code || '/', 1, false, 'expense')
            RETURNING id
            """, new { id = Guid.CreateVersion7(), code, name = "حساب " + code });
    }

    private async Task<PayrollItem?> ItemAsync(string code)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.QuerySingleOrDefaultAsync<PayrollItem>("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, category_code AS CategoryCode,
                   nature AS Nature, account_id AS AccountId,
                   manual_sort_code AS ManualSortCode
            FROM payroll_items WHERE code = @code
            """, new { code });
    }

    private async Task<string> CreateEarningItemAsync(string code, Guid accountId,
        int? manualSortCode)
    {
        await Repo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.CreateVersion7(), Code = code, NameAr = "بند " + code,
            CategoryCode = "earning", Nature = PayrollItemNatures.Addition,
            AccountId = accountId, ManualSortCode = manualSortCode
        });
        return code;
    }

    [Fact]
    public async Task Manual_code_only_update_keeps_the_linked_account()
    {
        var account = await AccountAsync("PAY-ACC-1");
        var code = await CreateEarningItemAsync("SORT_1", account, manualSortCode: null);

        await Repo().UpdateItemManualSortCodeAsync(
            (await ItemAsync(code))!.Id, 150);

        var item = await ItemAsync(code);
        Assert.Equal(150, item!.ManualSortCode);
        Assert.Equal(account, item.AccountId);
        Assert.Equal(PayrollItemNatures.Addition, item.Nature);
    }

    [Fact]
    public async Task Manual_code_only_update_never_clears_the_account_even_when_repeated()
    {
        var account = await AccountAsync("PAY-ACC-2");
        var code = await CreateEarningItemAsync("SORT_2", account, manualSortCode: 110);
        var id = (await ItemAsync(code))!.Id;

        await Repo().UpdateItemManualSortCodeAsync(id, 120);
        await Repo().UpdateItemManualSortCodeAsync(id, 130);
        await Repo().UpdateItemManualSortCodeAsync(id, null);

        var item = await ItemAsync(code);
        Assert.Null(item!.ManualSortCode);
        Assert.Equal(account, item.AccountId);
    }

    [Fact]
    public async Task Accounting_update_still_writes_nature_account_and_code_together()
    {
        var account = await AccountAsync("PAY-ACC-3");
        var code = await CreateEarningItemAsync("SORT_3", account, manualSortCode: 100);
        var id = (await ItemAsync(code))!.Id;

        await Repo().UpdateItemAccountingAsync(id, PayrollItemNatures.Deduction,
            account, 320);

        var item = await ItemAsync(code);
        Assert.Equal(PayrollItemNatures.Deduction, item!.Nature);
        Assert.Equal(account, item.AccountId);
        Assert.Equal(320, item.ManualSortCode);
    }

    [Fact]
    public async Task Deduction_item_keeps_its_account_when_only_the_code_changes()
    {
        var account = await AccountAsync("PAY-ACC-4");
        await Repo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.CreateVersion7(), Code = "SORT_DED", NameAr = "خصم",
            CategoryCode = "deduction", Nature = PayrollItemNatures.Deduction,
            AccountId = account
        });
        var id = (await ItemAsync("SORT_DED"))!.Id;

        await Repo().UpdateItemManualSortCodeAsync(id, 310);

        var item = await ItemAsync("SORT_DED");
        Assert.Equal(310, item!.ManualSortCode);
        Assert.Equal(account, item.AccountId);
    }

    [Fact]
    public async Task Unknown_item_is_rejected()
    {
        await Assert.ThrowsAsync<ValidationAppException>(async () =>
            await Repo().UpdateItemManualSortCodeAsync(Guid.CreateVersion7(), 100));
    }
}
