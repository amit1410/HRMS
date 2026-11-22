using ClosedXML.Excel;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Tests;

public sealed partial class EmployeeBulkImportExecutionTests
{
    [Fact]
    public async Task Separate_address_sheets_create_mirror_patch_and_upsert_without_duplicate_records()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1, manualEmployeeCode: "ADDRESS001", currentTemplate: true, editWorkbook: x =>
        {
            SetCell(x.Worksheet("Employees"), 2, "Permanent Address same as Current Address", "Yes");
            SetCell(x.Worksheet("Employees"), 2, "Mobile Number", "0005550123");
            FillAddress(x.Worksheet("Current Address"), 2, "address001", "First line", "Unit 5", "MUM");
        });
        var create = await f.PrepareAsync(workbook);
        Assert.True(create.Succeeded, create.Message);
        var createId = create.Value!.OperationId;
        Assert.Equal(1, (await f.ConfirmAsync(createId, create.Value.ConfirmationToken, workbook)).Value!.SucceededRows);
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(createId));
        var original = await Addresses("ADDRESS001");
        Assert.Equal(2, original.Count);
        Assert.All(original.Values, address =>
        {
            Assert.Equal(("India", "Maharashtra", "Mumbai"), (address.Country, address.State, address.City));
            Assert.Equal(("First line", "Unit 5", "004002"), (address.AddressLine1, address.AddressLine2, address.ZipCode));
        });

        var update = UpdateWorkbook([("Manual Employee Code", ["address001"])], x =>
            AppendUpdateSheet(x, "Current Address", ["Employee Code", "Address Line 2", "District"],
                ["ADDRESS001", "#CLEAR", "Updated district"]));
        var updateId = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(update));
        var updateStatus = (await f.Execution.GetStatusAsync(updateId)).Value!;
        Assert.True(updateStatus.SucceededRows == 1, System.Text.Json.JsonSerializer.Serialize(updateStatus.Rows));
        var updated = await Addresses("ADDRESS001");
        Assert.All(updated, pair =>
        {
            Assert.Equal(original[pair.Key].Id, pair.Value.Id);
            Assert.Equal("Mumbai", pair.Value.City);
            Assert.Equal("First line", pair.Value.AddressLine1);
            Assert.Null(pair.Value.AddressLine2);
            Assert.Equal("Updated district", pair.Value.District);
        });

        var upsert = await f.CreateWorkbookAsync(2, manualEmployeeCode: "ADDRESS002", currentTemplate: true, editWorkbook: x =>
        {
            var employees = x.Worksheet("Employees");
            employees.Row(2).Clear(XLClearOptions.Contents);
            SetCell(employees, 2, "Manual Employee Code", "ADDRESS001");
            SetCell(employees, 2, "Permanent Address same as Current Address", "No");
            SetCell(x.Worksheet("Permanent Address"), 2, "Employee Code", "ADDRESS001");
            SetCell(x.Worksheet("Permanent Address"), 2, "Address Line 1", "Independent address");
            FillAddress(x.Worksheet("Current Address"), 2, "ADDRESS002", "New current", "Suite 4", "Small locality");
            FillAddress(x.Worksheet("Permanent Address"), 3, "ADDRESS002", "New permanent", "Home", "MUM");
        });
        var upsertId = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(upsert, EmployeeImportMode.Upsert), EmployeeImportMode.Upsert);
        Assert.Equal(2, (await f.Execution.GetStatusAsync(upsertId)).Value!.SucceededRows);
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(upsertId));
        Assert.Equal("Independent address", (await Addresses("ADDRESS001"))[AddressType.Permanent].AddressLine1);
        var created = await Addresses("ADDRESS002");
        Assert.Equal(2, created.Count);
        Assert.Equal("Small locality", created[AddressType.Current].City);
        Assert.Equal("Mumbai", created[AddressType.Permanent].City);

        await using var db = f.Database.CreateIsolatedContext(f.Tenant);
        var employee = await db.Employees.SingleAsync(x => x.EmployeeCode == "ADDRESS001");
        var contact = await db.EmployeeContacts.SingleAsync(x => x.EmployeeId == employee.Id);
        Assert.False(contact.SameAsCurrentAddress);
        Assert.Equal("0005550123", contact.OfficialPhone);
        Assert.Equal(EmploymentType.FullTime, (await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == employee.Id)).EmploymentType);
        Assert.True(await db.EmployeeAuditLogs.AnyAsync(x => x.ImportBatchId == updateId && x.Section == "Address"));

        async Task<Dictionary<AddressType, HRMS.Domain.Entities.EmployeeAddress>> Addresses(string code)
        {
            await using var context = f.Database.CreateIsolatedContext(f.Tenant);
            var id = await context.Employees.Where(x => x.EmployeeCode == code).Select(x => x.Id).SingleAsync();
            return await context.EmployeeAddresses.Where(x => x.EmployeeId == id).ToDictionaryAsync(x => x.AddressType);
        }
    }

    [Theory]
    [InlineData("city", "master.parent_mismatch")]
    [InlineData("mirror", "address.same_as_current_conflict")]
    [InlineData("legacy", "address.layout_conflict")]
    [InlineData("version", "workbook.version_unsupported")]
    public async Task Separate_address_layout_rejects_ambiguous_inputs(string scenario, string issue)
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var bytes = await f.CreateWorkbookAsync(1, manualEmployeeCode: "ADDRESS001", currentTemplate: true, editWorkbook: x =>
        {
            var current = x.Worksheet("Current Address");
            FillAddress(current, 2, "ADDRESS001", "Current address", "Unit 5", "MUM");
            if (scenario == "city") SetCell(current, 2, "State", "CA");
            if (scenario == "mirror")
            {
                SetCell(x.Worksheet("Employees"), 2, "Permanent Address same as Current Address", "Yes");
                FillAddress(x.Worksheet("Permanent Address"), 2, "ADDRESS001", "Conflicting address", "Unit", "MUM");
            }
            if (scenario == "legacy") AppendUpdateSheet(x, "EmployeeAddresses", ["Employee Code", "Address Type"], ["ADDRESS001", "Permanent"]);
            if (scenario == "version") x.Worksheet("Instructions").Cell("B1").Value = "5";
        });
        using var stream = new MemoryStream(bytes);
        var result = await f.Validation.ValidateAsync(stream);
        if (result.Value is null)
        {
            Assert.False(result.Succeeded);
            Assert.NotEmpty(result.Errors!);
            var execution = await f.Validation.ValidateForExecutionAsync(stream);
            Assert.Equal(issue, execution.DiagnosticCode);
        }
        else Assert.Contains(result.Value.Rows.SelectMany(row => row.Issues), x => x.ErrorCode == issue);
    }

    private static void FillAddress(IXLWorksheet sheet, int row, string code, string line, string unit, string city)
    {
        SetCell(sheet, row, "Employee Code", code);
        SetCell(sheet, row, "Address Line 1", line);
        SetCell(sheet, row, "Address Line 2", unit);
        SetCell(sheet, row, "Country", "IN");
        SetCell(sheet, row, "State", "MH");
        SetCell(sheet, row, "City / Town", city);
        SetCell(sheet, row, "Postal Code / Pincode", "004002");
    }
}
