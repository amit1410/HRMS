using System.Reflection;
using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Xml.Linq;
using ClosedXML.Excel;
using HRMS.API.Controllers;
using HRMS.API.Security;
using HRMS.Application.Abstractions;
using HRMS.Application.Services;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Tests;

public sealed class EmployeeBulkUploadTemplateTests
{
    private static readonly Guid Tenant = SeedData.TenantIds.Demo01;

    [Fact]
    public async Task Workbook_business_columns_follow_the_current_employee_forms()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        using var workbook = Open(await GenerateAsync(harness));
        var employees = Headers(workbook.Worksheet("Employees"));
        var personal = FrontendLabels("PersonalDetailsForm");
        var contact = FrontendLabels("ContactDetailsForm");
        var address = FrontendLabels("AddressDetailsForm");
        var employment = FrontendLabels("EmploymentSectionForm");
        var addressBody = address.Where(label => label != "Permanent Address same as Current Address");
        foreach (var name in new[] { "Current Address", "Permanent Address" })
            Assert.Equal(addressBody, Headers(workbook.Worksheet(name)).Skip(2));

        var mapped = personal.Concat(contact).Concat(employment).Concat(address.Except(addressBody))
            .Select(label => label.ToLowerInvariant() switch
            {
                "employee code" => "Manual Employee Code",
                "effective date" => "Employment Effective From",
                "change type" => "Employment Change Reason",
                "change reason (optional)" => "Position Change Reason Code",
                "organisation" => "Organization Code",
                "line of business" => "LOB Code",
                "sub-department" => "Sub Department Code",
                "sub-section" => "Sub Section Code",
                "sub-function" => "Sub Function Code",
                "location" => "Country Location Code",
                "birth country" or "birth state" or "birth city" or "holding company" or "department" or
                    "section" or "function" or "grade" or "designation" or "employee type" or "work location" => label + " Code",
                "gratuity applicable" => "Gratuity",
                "pension applicable" => "Pension",
                _ => label
            }).Append("Manager Employee Code");
        Assert.Equal(mapped.Order(StringComparer.OrdinalIgnoreCase), employees.Select(RemoveRequired).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        AssertModeledChild("EmployeeFamily", "FamilyDetailsForm", ["Is Nominee", "Is Dependent"]);
        AssertModeledChild("EmployeeBankDetails", "BankDetailsForm", [], label => label == "Bank" ? "Bank Code" : label);
        AssertModeledChild("EmployeePreviousEmployment", "PreviousEmploymentForm", []);

        void AssertModeledChild(string sheet, string component, string[] checkboxes, Func<string, string>? map = null)
        {
            var ui = FrontendLabels(component).Concat(checkboxes).Select(map ?? (label => label));
            var excel = Headers(workbook.Worksheet(sheet)).Skip(2).Where(label => label != "Clear Optional Fields").Select(RemoveRequired);
            Assert.Equal(ui.Order(StringComparer.OrdinalIgnoreCase), excel.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        }

        static string RemoveRequired(string label) => label.TrimEnd('*', ' ');
        static string[] FrontendLabels(string component, [System.Runtime.CompilerServices.CallerFilePath] string testPath = "")
        {
            var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(testPath)))!;
            var source = File.ReadAllText(Path.Combine(root, "Frontend", "HRMS.Web", "src", "pages", "employees", component + ".tsx"));
            return Regex.Matches(source, "<(?:TextField|SelectField|SearchableSelect|CheckboxField)\\b[^>]*?\\blabel=\"([^\"]+)\"")
                .Select(match => match.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    [Fact]
    public async Task Workbook_has_required_sheets_columns_comments_formats_and_valid_xlsx_content()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        var bytes = await GenerateAsync(harness);

        Assert.StartsWith("PK", System.Text.Encoding.ASCII.GetString(bytes, 0, 2));
        using var workbook = Open(bytes);
        var requiredSheets = new[]
        {
            "Instructions", "Employees", "Holding Companies", "Lines of Business", "Organizations", "Departments",
            "Sub Departments", "Sections", "Sub Sections", "Functions", "Sub Functions", "Grades", "Designations",
            "Employee Types", "Work Locations", "Position Change Reasons", "Banks", "Countries", "States", "Cities",
            "Current Address", "Permanent Address", "EmployeeFamily", "EmployeeBankDetails", "EmployeePreviousEmployment", "EmployeeSupervisors"
        };
        var workbookSheetNames = workbook.Worksheets.Select(x => x.Name).ToArray();
        Assert.All(requiredSheets, name => Assert.Contains(name, workbookSheetNames));
        Assert.Equal(XLWorksheetVisibility.Hidden, workbook.Worksheet("_Lists").Visibility);
        var instructions = ColumnValues(workbook.Worksheet("Instructions"), 1);
        Assert.Contains(instructions, line => line.Contains("Create or Update"));
        Assert.Contains(instructions, line => line.Contains("#CLEAR"));

        var employees = workbook.Worksheet("Employees");
        Assert.Equal("First Name *", employees.Cell(1, HeaderColumn(employees, "First Name *")).GetString());
        Assert.NotNull(employees.Cell(1, HeaderColumn(employees, "First Name *")).GetComment());
        Assert.Contains("Department Code *", Headers(employees));
        Assert.Contains("Designation Code *", Headers(employees));
        Assert.Equal("4", workbook.Worksheet("Instructions").Cell("B1").GetString());
        Assert.DoesNotContain("Referred By Employee Code", Headers(employees));
        Assert.DoesNotContain("Notice Period", Headers(employees));
        Assert.DoesNotContain("Contract ID", Headers(employees));
        Assert.Equal(1, Headers(employees).Count(x => x.Contains("Date of Joining", StringComparison.Ordinal)));
        Assert.DoesNotContain("Employee Code *", Headers(employees));
        Assert.Equal("yyyy-mm-dd", employees.Cell(2, HeaderColumn(employees, "Date of Joining *")).Style.DateFormat.Format);
        Assert.Equal("yyyy-mm-dd", employees.Cell(10001, HeaderColumn(employees, "Date of Joining *")).Style.DateFormat.Format);
        AssertFrozenHeader(bytes, "Employees");
        Assert.True(employees.AutoFilter.IsEnabled);
        AssertValidationRangesAreNonEmpty(bytes);

        Assert.DoesNotContain("EmployeeAddresses", workbookSheetNames);
        Assert.DoesNotContain("EmployeeEducation", workbookSheetNames);
        foreach (var name in new[] { "Current Address", "Permanent Address" })
            Assert.Equal(["Employee Code", "Address Record ID", "Address Line 1", "Address Line 2", "Country", "State", "District", "City / Town", "Postal Code / Pincode"], Headers(workbook.Worksheet(name)));
        Assert.Contains("Bank Code *", Headers(workbook.Worksheet("EmployeeBankDetails")));
        Assert.Contains("Previous Employment ID", Headers(workbook.Worksheet("EmployeePreviousEmployment")));
        Assert.Contains("Time Manager Code", Headers(workbook.Worksheet("EmployeeSupervisors")));
        Assert.DoesNotContain("L1 Manager Code", Headers(workbook.Worksheet("EmployeeSupervisors")));
        Assert.DoesNotContain("EmployeeJobStatusHistory", workbookSheetNames);
        var bank = workbook.Worksheet("EmployeeBankDetails");
        Assert.Equal("@", bank.Cell(2, HeaderColumn(bank, "Account Number *")).Style.NumberFormat.Format);
    }

    private static void AssertValidationRangesAreNonEmpty(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        XNamespace spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var validationCount = 0;
        foreach (var entry in archive.Entries.Where(entry =>
                     entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) &&
                     entry.FullName.EndsWith(".xml", StringComparison.Ordinal)))
        {
            using var stream = entry.Open();
            foreach (var rule in XDocument.Load(stream).Descendants(spreadsheet + "dataValidation"))
            {
                validationCount++;
                Assert.False(string.IsNullOrWhiteSpace((string?)rule.Attribute("sqref")),
                    $"Validation rule in {entry.FullName} has no target range.");
            }
        }
        Assert.True(validationCount > 0);
    }

    [Fact]
    public async Task Master_sheets_include_only_active_tenant_records_and_parent_codes_without_guids()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        using (var context = harness.CreateContext())
        {
            var inactive = await context.Departments.SingleAsync(x => x.TenantId == Tenant && x.Code == "ENG");
            inactive.IsActive = false;
            await context.SaveChangesAsync();
        }
        harness.ActAs(SeedData.TenantIds.Demo02);
        using (var foreignContext = harness.CreateContext())
        {
            foreignContext.HoldingCompanies.Add(new HoldingCompany
            {
                Id = Guid.NewGuid(), TenantId = SeedData.TenantIds.Demo02,
                Code = "FOREIGN-HOLDING-SHOULD-NOT-APPEAR", Name = "Foreign tenant master", IsActive = true
            });
            await foreignContext.SaveChangesAsync();
        }
        harness.ActAs(Tenant);

        using var workbook = Open(await GenerateAsync(harness));
        var departments = workbook.Worksheet("Departments");
        Assert.DoesNotContain("ENG", ColumnValues(departments, 1));
        Assert.Contains("Holding Companies", workbook.Worksheets.Select(x => x.Name));
        var lobs = workbook.Worksheet("Lines of Business");
        var lobRow = FindRow(lobs, "LOB-IT");
        Assert.Equal("HC01", lobs.Cell(lobRow, 4).GetString());
        Assert.DoesNotContain("FOREIGN-HOLDING-SHOULD-NOT-APPEAR", AllText(workbook));
        Assert.DoesNotContain("Foreign tenant master", AllText(workbook));
        var workbookValues = AllText(workbook)
            .Concat(workbook.Worksheet("_Lists").CellsUsed().Select(x => x.GetString())).ToArray();
        Assert.DoesNotContain("EMP-001", workbookValues);
        Assert.DoesNotContain(workbookValues, value => Regex.IsMatch(value, @"\b[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b"));
    }

    [Fact]
    public async Task Employee_master_and_dependent_dropdowns_use_code_lists_and_parent_mappings()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        using var workbook = Open(await GenerateAsync(harness));
        var employees = workbook.Worksheet("Employees");

        AssertListValidation(employees, "Department Code *", "List_Departments");
        AssertListValidation(employees, "Gender", "List_Gender");
        AssertListValidation(employees, "Job Status *", "List_JobStatus");
        AssertListValidation(employees, "Citizenship Country", "List_Citizenship");
        AssertListValidation(employees, "LOB Code", "Map_Holding_Companies_Lines_of_Business");
        AssertListValidation(employees, "Sub Department Code", "Map_Departments_Sub_Departments");
        AssertListValidation(employees, "Section Code", "Map_Sub_Departments_Sections");
        AssertListValidation(employees, "Sub Section Code", "Map_Sections_Sub_Sections");
        AssertListValidation(employees, "Sub Function Code", "Map_Functions_Sub_Functions");
        AssertListValidation(employees, "Birth State Code", "Map_Countries_States");
        AssertListValidation(employees, "Birth City Code", "Map_States_Cities");

        var organization = HeaderColumn(employees, "Organization Code");
        Assert.Contains("List_Organizations", employees.Cell(2, organization).GetDataValidation().Value);
        AssertListValidation(workbook.Worksheet("EmployeeBankDetails"), "Bank Code *", "List_Banks");
        AssertListValidation(workbook.Worksheet("EmployeeFamily"), "Gender", "List_Gender");
        foreach (var name in new[] { "Current Address", "Permanent Address" })
        {
            var address = workbook.Worksheet(name);
            AssertListValidation(address, "State", "Map_Countries_States");
            AssertListValidation(address, "City / Town", "Map_States_Cities");
            Assert.Contains("$E2&\"|\"&$F2", address.Cell(2, HeaderColumn(address, "City / Town")).GetDataValidation().Value);
        }
    }

    [Fact]
    public async Task Empty_tenant_master_lists_still_produce_a_valid_workbook_and_blank_dropdowns()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        using (var context = harness.CreateContext())
        {
            foreach (var row in await context.Departments.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.HoldingCompanies.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.LinesOfBusiness.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.Organisations.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.Designations.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.SubDepartments.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.Sections.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.SubSections.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.Functions.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.SubFunctions.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.Grades.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.EmployeeTypes.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.WorkLocations.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.CostCenters.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            foreach (var row in await context.PositionChangeReasons.Where(x => x.TenantId == Tenant).ToListAsync()) row.IsActive = false;
            await context.SaveChangesAsync();
        }

        using var workbook = Open(await GenerateAsync(harness));
        Assert.Empty(ColumnValues(workbook.Worksheet("Departments"), 1).Skip(1));
        AssertListValidation(workbook.Worksheet("Employees"), "Department Code *", "List_Empty");
        Assert.Contains("Employees", workbook.Worksheets.Select(x => x.Name));
    }

    [Fact]
    public async Task Large_master_lists_exceed_inline_validation_limits_and_remain_code_based()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        using (var context = harness.CreateContext())
        {
            for (var i = 0; i < 1200; i++)
                context.Departments.Add(new Department
                {
                    Id = Guid.NewGuid(), TenantId = Tenant, Code = $"D{i:0000}", Name = $"Department {i:0000}", IsActive = true
                });
            await context.SaveChangesAsync();
        }

        using var workbook = Open(await GenerateAsync(harness));
        var departments = workbook.Worksheet("Departments");
        Assert.True(departments.LastRowUsed()!.RowNumber() >= 1202);
        AssertListValidation(workbook.Worksheet("Employees"), "Department Code *", "List_Departments");
        Assert.Contains("D1199", ColumnValues(departments, 1));
    }

    [Fact]
    public void Download_endpoint_requires_employee_import_permission()
    {
        var method = typeof(EmployeeBulkUploadTemplateController).GetMethod(nameof(EmployeeBulkUploadTemplateController.Download));
        Assert.NotNull(method);
        var permission = method!.GetCustomAttribute<HasPermissionAttribute>();
        Assert.NotNull(permission);
        Assert.Equal(Permissions.Employee.Import, permission!.Permission);
    }

    [Fact]
    public async Task Template_requires_an_authenticated_tenant_context()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        harness.ActAs(null);
        var service = new EmployeeBulkUploadTemplateService(harness.CreateContext(), harness.TenantContext);

        var result = await service.GenerateAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(HRMS.Application.Common.ResultStatus.Unauthorized, result.Status);
    }

    [Fact]
    public async Task Template_row_validation_range_uses_configured_maximum()
    {
        using var harness = await OrganizationTestHarness.CreateAsync();
        var service = new EmployeeBulkUploadTemplateService(harness.CreateContext(), harness.TenantContext,
            new EmployeeBulkUploadOptions { MaximumEmployeeRows = 5000 });
        var result = await service.GenerateAsync();
        Assert.True(result.Succeeded, result.Message);
        using var workbook = Open(result.Value!);
        var employees = workbook.Worksheet("Employees");
        var dateColumn = HeaderColumn(employees, "Date of Joining *");
        Assert.Equal("yyyy-mm-dd", employees.Cell(5001, dateColumn).Style.DateFormat.Format);
        Assert.NotEqual("yyyy-mm-dd", employees.Cell(5002, dateColumn).Style.DateFormat.Format);
    }

    private static async Task<byte[]> GenerateAsync(OrganizationTestHarness harness)
    {
        var service = new EmployeeBulkUploadTemplateService(harness.CreateContext(), harness.TenantContext);
        var result = await service.GenerateAsync();
        Assert.True(result.Succeeded, result.Message);
        return result.Value!;
    }

    private static XLWorkbook Open(byte[] bytes) => new(new MemoryStream(bytes));

    private static IReadOnlyList<string> Headers(IXLWorksheet sheet) =>
        sheet.Row(1).CellsUsed().Select(x => x.GetString()).ToArray();

    private static int HeaderColumn(IXLWorksheet sheet, string header) =>
        Headers(sheet).Select((name, index) => (name, index)).Single(x => x.name == header).index + 1;

    private static IReadOnlyList<string> ColumnValues(IXLWorksheet sheet, int column) =>
        sheet.Column(column).CellsUsed().Skip(1).Select(x => x.GetString()).ToArray();

    private static int FindRow(IXLWorksheet sheet, string code)
    {
        var row = sheet.Column(1).CellsUsed().Single(x => x.GetString() == code);
        return row.Address.RowNumber;
    }

    private static IEnumerable<string> AllText(XLWorkbook workbook) => workbook.Worksheets
        .SelectMany(sheet => sheet.CellsUsed().Select(cell => cell.GetString()));

    private static void AssertListValidation(IXLWorksheet sheet, string header, string expectedText)
    {
        var validation = sheet.Cell(2, HeaderColumn(sheet, header)).GetDataValidation();
        Assert.Equal(XLAllowedValues.List, validation.AllowedValues);
        Assert.Contains(expectedText, validation.Value);
    }

    private static void AssertFrozenHeader(byte[] bytes, string sheetName)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var workbook = XDocument.Load(archive.GetEntry("xl/workbook.xml")!.Open());
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var sheetIndex = workbook.Root!.Element(ns + "sheets")!.Elements(ns + "sheet")
            .Single(x => (string?)x.Attribute("name") == sheetName).Attribute("sheetId")!.Value;
        var entry = archive.GetEntry($"xl/worksheets/sheet{sheetIndex}.xml")!;
        var document = XDocument.Load(entry.Open());
        var pane = document.Root!.Element(ns + "sheetViews")!.Element(ns + "sheetView")!.Element(ns + "pane");
        Assert.Equal("1", (string?)pane?.Attribute("ySplit"));
    }
}
