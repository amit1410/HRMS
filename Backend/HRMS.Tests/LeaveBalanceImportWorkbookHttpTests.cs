using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.Tests;

public sealed class LeaveBalanceImportWorkbookHttpTests(HrmsApiFactory factory) : IClassFixture<HrmsApiFactory>
{
    private const string ImportUrl = "/api/leave-balances/import";
    private const string WorkbookMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    [Fact]
    public async Task Downloads_tenant_workbook_and_uploads_it_back_to_post_the_resolved_opening_balance()
    {
        var employeeId = Guid.NewGuid();
        var typeId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        const string employeeCode = "LB-QA-EMP";
        const string typeCode = "0073";
        const string periodCode = "2031";
        const string otherCode = "OTHER-TENANT-QA";
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<HrmsDbContext>();
            var tenant = SeedData.TenantIds.Demo01;
            db.Employees.Add(new Employee { Id = employeeId, TenantId = tenant, EmployeeCode = employeeCode,
                FirstName = "Balance", LastName = "Fixture", Email = "leave-balance-fixture@example.test", DateOfJoining = new(2020, 1, 1) });
            db.LeaveTypes.Add(new LeaveType { Id = typeId, TenantId = tenant, Code = typeCode, Name = "Test Opening Leave" });
            db.LeavePeriods.Add(new LeavePeriod { Id = periodId, TenantId = tenant, Code = periodCode, Name = "Opening Year 2031",
                StartDate = new(2031, 1, 1), EndDate = new(2031, 12, 31) });
            await db.SaveChangesAsync();
        });
        var other = await factory.CreateTestTenantAsync("LB");
        await factory.ExecuteInTenantScopeAsync($"http://{other.Host}", async services =>
        {
            var db = services.GetRequiredService<HrmsDbContext>();
            db.LeaveTypes.Add(new LeaveType { TenantId = other.TenantId, Code = otherCode, Name = "Other Tenant Type" });
            db.LeavePeriods.Add(new LeavePeriod { TenantId = other.TenantId, Code = otherCode, Name = "Other Tenant Period",
                StartDate = new(2031, 1, 1), EndDate = new(2031, 12, 31) });
            await db.SaveChangesAsync();
        });

        using var client = factory.CreateClientFor(HrmsApiFactory.Demo01Host);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Create(
            SeedData.Users[0].Id, SeedData.TenantIds.Demo01, "DEMO01", "admin@demo01.com",
            roles: [RoleNames.TenantAdmin], permissions: [Permissions.Leave.BalanceImport]));
        using var download = await client.GetAsync($"{ImportUrl}/template");
        download.EnsureSuccessStatusCode();
        Assert.Equal(WorkbookMimeType, download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("leave-balance-import-template.xlsx", download.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        Assert.True(download.Headers.CacheControl?.NoStore);
        var bytes = await download.Content.ReadAsByteArrayAsync();
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var master = workbook.Worksheet("Master Data");
        Assert.DoesNotContain(master.CellsUsed(), cell => cell.GetString() == otherCode);
        var fromList = workbook.DefinedName("LeaveTypeCodes")!.Ranges.Single().Cells().Single(cell => cell.GetString() == typeCode).GetString();
        var periodFromList = workbook.DefinedName("LeavePeriodCodes")!.Ranges.Single().Cells().Single(cell => cell.GetString() == periodCode).GetString();
        var import = workbook.Worksheet("Import");
        import.Cell("A3").Value = employeeCode;
        import.Cell("B3").Value = fromList;
        import.Cell("C3").Value = periodFromList;
        import.Cell("D3").Value = 4.25;
        import.Cell("E3").Value = new DateTime(2031, 1, 1);
        master.Cell("A12").Value = "Ignore data outside the Import sheet";
        using var upload = new MemoryStream();
        workbook.SaveAs(upload);

        var preview = await UploadAsync(client, upload.ToArray());
        Assert.Equal("Validated", preview.GetProperty("status").GetString());
        Assert.Equal(1, preview.GetProperty("totalRows").GetInt32());
        Assert.Equal(1, preview.GetProperty("validRows").GetInt32());
        var batchId = preview.GetProperty("id").GetGuid();
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<HrmsDbContext>();
            var row = await db.LeaveBalanceImportRows.SingleAsync(item => item.BatchId == batchId);
            Assert.Equal(3, row.RowNumber);
            Assert.Equal(typeId, row.LeaveTypeId);
            Assert.Equal(periodId, row.LeavePeriodId);
        });

        using var result = await client.PostAsync($"{ImportUrl}/{batchId:D}/commit", null);
        result.EnsureSuccessStatusCode();
        var committed = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.Equal("Committed", committed.GetProperty("status").GetString());
        Assert.Equal(1, committed.GetProperty("importedRows").GetInt32());
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<HrmsDbContext>();
            var balance = await db.EmployeeLeaveBalances.SingleAsync(item => item.EmployeeId == employeeId);
            Assert.Equal(typeId, balance.LeaveTypeId);
            Assert.Equal(periodId, balance.LeavePeriodId);
            Assert.Equal(4.25m, balance.GrantedQuantity);
            var ledger = await db.LeaveBalanceTransactions.SingleAsync(item => item.EmployeeId == employeeId);
            Assert.Equal(LeaveBalanceTransactionType.Opening, ledger.TransactionType);
            Assert.Equal(batchId.ToString("D"), ledger.SourceReference);
        });

        import.Cell("B3").Value = otherCode;
        import.Cell("C3").Value = otherCode;
        using var invalidWorkbook = new MemoryStream();
        workbook.SaveAs(invalidWorkbook);
        var invalid = await UploadAsync(client, invalidWorkbook.ToArray());
        Assert.Equal("Invalid", invalid.GetProperty("status").GetString());
        var report = await client.GetFromJsonAsync<JsonElement>($"{ImportUrl}/{invalid.GetProperty("id").GetGuid():D}/errors");
        var error = Assert.Single(report.GetProperty("data").EnumerateArray());
        Assert.Equal(3, error.GetProperty("rowNumber").GetInt32());
        Assert.Contains("LeaveTypeCode", error.GetProperty("errorMessage").GetString()!);
        Assert.Contains("LeavePeriod", error.GetProperty("errorMessage").GetString()!);
    }

    private static async Task<JsonElement> UploadAsync(HttpClient client, byte[] workbook)
    {
        using var body = new MultipartFormDataContent();
        using var file = new ByteArrayContent(workbook);
        file.Headers.ContentType = new MediaTypeHeaderValue(WorkbookMimeType);
        body.Add(file, "file", "leave-balance-import-template.xlsx");
        using var response = await client.PostAsync($"{ImportUrl}/validate", body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
    }
}
