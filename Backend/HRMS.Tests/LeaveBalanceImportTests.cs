using System.Text;
using ClosedXML.Excel;
using HRMS.API.Controllers;
using HRMS.Application.Common;
using HRMS.Application.Services;
using HRMS.Domain.Entities;
using HRMS.Infrastructure.Persistence;
using HRMS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using HRMS.API.Security;
using HRMS.Domain.Authorization;

namespace HRMS.Tests;

public sealed class LeaveBalanceImportTests
{
    [Fact]
    public async Task Template_returns_the_import_contract_and_current_tenant_dropdowns_as_an_xlsx_download()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = Service(context, ids);
        var controller = new LeaveBalanceImportsController(service);
        var otherTenant = Guid.NewGuid();
        await using (var foreign = db.CreateContext(new TestTenantContext(otherTenant)))
        {
            foreign.Tenants.Add(new Tenant { Id = otherTenant, TenantCode = "OTHER", Host = "other.local", ShardKey = "other", TenantName = "Other test" });
            foreign.LeaveTypes.Add(new LeaveType { TenantId = otherTenant, Code = "FOREIGN", Name = "Other tenant", IsActive = true });
            foreign.LeavePeriods.Add(new LeavePeriod { TenantId = otherTenant, Code = "FOREIGN", Name = "Other tenant", StartDate = new(2027, 1, 1), EndDate = new(2027, 12, 31), IsActive = true });
            await foreign.SaveChangesAsync();
        }
        context.LeaveTypes.Add(new LeaveType { TenantId = ids.Tenant, Code = "INACTIVE", Name = "Inactive type", IsActive = false });
        context.LeavePeriods.Add(new LeavePeriod { TenantId = ids.Tenant, Code = "INACTIVE", Name = "Inactive period", StartDate = new(2025, 1, 1), EndDate = new(2025, 12, 31), IsActive = false });
        await context.SaveChangesAsync();

        var file = Assert.IsType<FileContentResult>(await controller.Template(CancellationToken.None));
        using var workbook = new XLWorkbook(new MemoryStream(file.FileContents));
        var import = workbook.Worksheet("Import");
        var master = workbook.Worksheet("Master Data");

        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.ContentType);
        Assert.Equal("leave-balance-import-template.xlsx", file.FileDownloadName);
        Assert.Equal(new[] { "EmployeeCode", "LeaveTypeCode", "LeavePeriod", "OpeningBalance", "EffectiveDate", "Remarks" }, import.Row(1).Cells(1, 6).Select(cell => cell.GetString()));
        Assert.Equal(XLWorksheetVisibility.Visible, master.Visibility);
        Assert.Equal("AL", master.Cell("A2").GetString());
        Assert.Equal("Annual Leave", master.Cell("B2").GetString());
        Assert.Equal("FY2027", master.Cell("D2").GetString());
        Assert.Equal(new DateTime(2027, 1, 1), master.Cell("F2").GetDateTime());
        Assert.Equal(new DateTime(2027, 12, 31), master.Cell("G2").GetDateTime());
        Assert.Equal(2, master.LastRowUsed()!.RowNumber());
        AssertDropdown(workbook, import, "B", "LeaveTypeCodes", "A", "AL");
        AssertDropdown(workbook, import, "C", "LeavePeriodCodes", "D", "FY2027");
    }

    [Fact]
    public async Task Template_refreshes_master_data_and_explains_missing_configuration()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = Service(context, ids);
        var first = await service.CreateTemplateAsync();
        (await context.LeaveTypes.SingleAsync()).IsActive = false;
        (await context.LeavePeriods.SingleAsync()).IsActive = false;
        await context.SaveChangesAsync();
        var second = await service.CreateTemplateAsync();

        using var original = new XLWorkbook(new MemoryStream(first.Value!));
        using var updated = new XLWorkbook(new MemoryStream(second.Value!));
        Assert.Equal("AL", original.Worksheet("Master Data").Cell("A2").GetString());
        var import = updated.Worksheet("Import");
        var master = updated.Worksheet("Master Data");
        Assert.Contains("active Leave Type", import.Cell("H2").GetString());
        Assert.Contains("active Leave Period", import.Cell("H3").GetString());
        Assert.True(master.Cell("A2").IsEmpty());
        Assert.True(master.Cell("D2").IsEmpty());
        Assert.Empty(import.DataValidations);
    }

    [Fact]
    public async Task Xlsx_reports_both_invalid_columns_at_the_excel_row_after_configuration_changes()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = Service(context, ids);
        var template = await service.CreateTemplateAsync();
        (await context.LeaveTypes.SingleAsync()).IsActive = false;
        await context.SaveChangesAsync();
        using var original = new XLWorkbook(new MemoryStream(template.Value!));
        var import = original.Worksheet("Import");
        import.Cell("A7").Value = "EMP-1";
        import.Cell("B7").Value = "AL";
        import.Cell("C7").Value = "PASTED-UNKNOWN-PERIOD";
        import.Cell("D7").Value = 2.5;
        import.Cell("E7").Value = new DateTime(2027, 1, 1);
        using var upload = new MemoryStream();
        original.SaveAs(upload);
        upload.Position = 0;

        var validated = await service.ValidateAsync("pasted.xlsx", upload);
        Assert.Equal(LeaveBalanceImportBatchStatus.Invalid, validated.Value!.Status);
        var row = Assert.Single((await service.ErrorsAsync(validated.Value.Id)).Value!);
        Assert.Equal(7, row.RowNumber);
        Assert.Contains("LeaveTypeCode", row.ErrorMessage!);
        Assert.Contains("LeavePeriod", row.ErrorMessage!);
        Assert.Equal(ResultStatus.Conflict, (await service.CommitAsync(validated.Value.Id)).Status);
        Assert.Empty(await context.LeaveBalanceTransactions.ToListAsync());
    }

    [Fact]
    public async Task Xlsx_with_only_a_master_sheet_is_not_imported()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = Service(context, ids);
        using var workbook = new XLWorkbook();
        var master = workbook.AddWorksheet("Master Data");
        master.Cell("A1").Value = "EmployeeCode";
        using var upload = new MemoryStream();
        workbook.SaveAs(upload);
        upload.Position = 0;

        var result = await service.ValidateAsync("master-only.xlsx", upload);
        Assert.Equal(ResultStatus.ValidationFailed, result.Status);
        Assert.Contains("Import worksheet", result.Message);
    }

    [Fact]
    public void Template_requires_the_balance_import_permission()
    {
        var method = typeof(LeaveBalanceImportsController).GetMethod(nameof(LeaveBalanceImportsController.Template));

        var permission = Assert.Single(method!.GetCustomAttributes(typeof(HasPermissionAttribute), inherit: true));
        Assert.Equal(Permissions.Leave.BalanceImport, ((HasPermissionAttribute)permission).Permission);
    }

    [Fact]
    public async Task Valid_csv_creates_opening_ledger_and_is_idempotent()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = new LeaveBalanceImportService(context, new TestTenantContext(ids.Tenant, ids.User), new LeaveBalanceTransactionPoster(context, new TestTenantContext(ids.Tenant, ids.User), TimeProvider.System), TimeProvider.System);
        var csv = $"EmployeeCode,LeaveTypeCode,LeavePeriod,OpeningBalance,EffectiveDate,Remarks\nEMP-1,AL,FY2027,5.500,2027-01-01,Opening import\n";

        var validated = await service.ValidateAsync("balances.csv", new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        Assert.True(validated.Succeeded);
        var committed = await service.CommitAsync(validated.Value!.Id);
        var replay = await service.CommitAsync(validated.Value.Id);

        Assert.True(committed.Succeeded);
        Assert.True(replay.Succeeded);
        Assert.Equal(LeaveBalanceImportBatchStatus.Committed, replay.Value!.Status);
        Assert.Equal(5.500m, await context.EmployeeLeaveBalances.Select(x => x.GrantedQuantity).SingleAsync());
        Assert.Equal(1, await context.LeaveBalanceTransactions.CountAsync());
        var ledger = await context.LeaveBalanceTransactions.SingleAsync();
        Assert.Equal(HRMS.Domain.Enums.LeaveBalanceTransactionType.Opening, ledger.TransactionType);
        Assert.Equal(HRMS.Domain.Enums.LeaveBalanceSourceType.BalanceImport, ledger.SourceType);
        Assert.Equal(validated.Value.Id.ToString("D"), ledger.SourceReference);
    }

    [Fact]
    public async Task Invalid_rows_are_staged_and_cannot_be_committed()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = new LeaveBalanceImportService(context, new TestTenantContext(ids.Tenant, ids.User), new LeaveBalanceTransactionPoster(context, new TestTenantContext(ids.Tenant, ids.User), TimeProvider.System), TimeProvider.System);
        var csv = "EmployeeCode,LeaveTypeCode,LeavePeriod,OpeningBalance,EffectiveDate\nUNKNOWN,AL,FY2027,2,2027-01-01\nEMP-1,AL,FY2027,3,2027-01-01\n";

        var result = await service.ValidateAsync("balances.csv", new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        var errors = await service.ErrorsAsync(result.Value!.Id);
        var commit = await service.CommitAsync(result.Value.Id);

        Assert.Equal(LeaveBalanceImportBatchStatus.Invalid, result.Value.Status);
        Assert.Equal(1, errors.Value!.Count);
        Assert.Equal(ResultStatus.Conflict, commit.Status);
        Assert.Empty(await context.LeaveBalanceTransactions.ToListAsync());
    }

    [Fact]
    public async Task Duplicate_rows_are_rejected_before_commit()
    {
        using var db = new SqliteInMemoryDatabase();
        var ids = await SeedAsync(db);
        await using var context = db.CreateContext(new TestTenantContext(ids.Tenant, ids.User));
        var service = new LeaveBalanceImportService(context, new TestTenantContext(ids.Tenant, ids.User), new LeaveBalanceTransactionPoster(context, new TestTenantContext(ids.Tenant, ids.User), TimeProvider.System), TimeProvider.System);
        var csv = "EmployeeCode,LeaveTypeCode,LeavePeriod,OpeningBalance,EffectiveDate\nEMP-1,AL,FY2027,2,2027-01-01\nEMP-1,AL,FY2027,3,2027-01-01\n";

        var result = await service.ValidateAsync("balances.csv", new MemoryStream(Encoding.UTF8.GetBytes(csv)));

        Assert.Equal(1, result.Value!.InvalidRows);
        Assert.Equal(LeaveBalanceImportBatchStatus.Invalid, result.Value.Status);
    }

    private static async Task<(Guid Tenant, Guid User)> SeedAsync(SqliteInMemoryDatabase db)
    {
        var tenant = Guid.NewGuid(); var user = Guid.NewGuid(); var employee = Guid.NewGuid(); var type = Guid.NewGuid(); var period = Guid.NewGuid();
        await using var context = db.CreateContext(new TestTenantContext(tenant, user));
        context.Tenants.Add(new Tenant { Id = tenant, TenantCode = "IMPORT", Host = "import.local", ShardKey = "import", TenantName = "Import test" });
        context.Users.Add(new User { Id = user, TenantId = tenant, Email = "importer@test.invalid", PasswordHash = "hash", FirstName = "Import", LastName = "User" });
        context.Employees.Add(new Employee { Id = employee, TenantId = tenant, EmployeeCode = "EMP-1", FirstName = "Test", LastName = "Employee", Email = "employee@test.invalid", DateOfJoining = new(2020, 1, 1) });
        context.LeaveTypes.Add(new LeaveType { Id = type, TenantId = tenant, Code = "AL", Name = "Annual Leave", IsActive = true });
        context.LeavePeriods.Add(new LeavePeriod { Id = period, TenantId = tenant, Code = "FY2027", Name = "FY2027", StartDate = new(2027, 1, 1), EndDate = new(2027, 12, 31), IsActive = true });
        await context.SaveChangesAsync();
        return (tenant, user);
    }

    private static LeaveBalanceImportService Service(HrmsDbContext context, (Guid Tenant, Guid User) ids)
    {
        var tenant = new TestTenantContext(ids.Tenant, ids.User);
        return new(context, tenant, new LeaveBalanceTransactionPoster(context, tenant, TimeProvider.System), TimeProvider.System);
    }

    private static void AssertDropdown(XLWorkbook workbook, IXLWorksheet import, string column, string rangeName, string sourceColumn, string code)
    {
        var named = Assert.Single(workbook.DefinedName(rangeName)!.Ranges);
        Assert.Equal("Master Data", named.Worksheet.Name);
        Assert.Equal($"{sourceColumn}2", named.FirstCell().Address.ToStringRelative());
        Assert.Equal($"{sourceColumn}2", named.LastCell().Address.ToStringRelative());
        Assert.Equal(code, named.FirstCell().GetString());
        var rule = Assert.Single(import.DataValidations.Where(item => item.Value.TrimStart('=') == rangeName));
        Assert.Equal(XLAllowedValues.List, rule.AllowedValues);
        Assert.True(rule.InCellDropdown);
        Assert.True(rule.ShowErrorMessage);
        Assert.Equal($"{column}2:{column}1048576", Assert.Single(rule.Ranges).RangeAddress.ToStringRelative());
    }
}
