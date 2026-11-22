using ClosedXML.Excel;

namespace HRMS.Tests.TestSupport;

internal static class LegacyEmployeeImportWorkbook
{
    public static void RestoreInputHeaders(XLWorkbook workbook)
    {
        if (!workbook.Worksheets.TryGetWorksheet("Instructions", out var instructions) || instructions.Cell("B1").GetString() != "4")
            return;
        instructions.Cell("B1").Value = "3";
        Restore("Employees", new Dictionary<string, string>
        {
            ["Title"] = "Salutation", ["PAN Number *"] = "PAN *", ["Citizenship Country"] = "Citizenship",
            ["Mobile Number"] = "Official Phone", ["Alternate Mobile Number"] = "Personal Phone",
            ["Permanent Address same as Current Address"] = "Same As Current Address"
        }, ["Emergency Number", "Cost Center Code", "Change Reason Description", "Business Role", "Grade Level", "Career Group", "Employment Type *", "Employment Status",
            "Confirmation Date", "Referred By Employee Code", "Notice Period", "Notice Period Unit", "Notice Start Date", "Notice End Date", "Notice Status",
            "Division", "PA/PSA", "Additional Employee Code", "Contract ID"]);
        Restore("EmployeeFamily", new Dictionary<string, string> { ["Title"] = "Salutation", ["Relationship *"] = "Relationship" }, ["Nationality"]);
        Restore("EmployeePreviousEmployment", new Dictionary<string, string> { ["Start Date"] = "Tenure From", ["End Date"] = "Tenure Till" }, ["Document Of Proof"]);
        workbook.Worksheet("Current Address").Delete();
        workbook.Worksheet("Permanent Address").Delete();
        Restore("EmployeeAddresses", new Dictionary<string, string>(), ["Employee Code", "Address Record ID", "Address Type", "Country Code", "State Code", "City Code", "District", "Zip Code", "Address Line 1", "Address Line 2", "House Number", "Clear Optional Fields"]);
        Restore("EmployeeEducation", new Dictionary<string, string>(), ["Employee Code", "Education Record ID", "Education Level", "Qualification *", "University", "Institute", "Education Type", "Area Of Specialization", "Year Of Passing", "Score", "Document Of Proof"]);

        void Restore(string name, Dictionary<string, string> aliases, string[] retainedLegacyHeaders)
        {
            var sheet = workbook.Worksheets.TryGetWorksheet(name, out var existing) ? existing : workbook.AddWorksheet(name);
            foreach (var cell in sheet.Row(1).CellsUsed())
                if (aliases.TryGetValue(cell.GetString(), out var legacy)) cell.Value = legacy;
            var column = sheet.Row(1).LastCellUsed()?.Address.ColumnNumber ?? 0;
            foreach (var header in retainedLegacyHeaders) sheet.Cell(1, ++column).Value = header;
        }
    }
}
