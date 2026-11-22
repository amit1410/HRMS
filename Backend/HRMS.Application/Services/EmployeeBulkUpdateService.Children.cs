using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed partial class EmployeeBulkUpdateService
{
    private static readonly string[] AddressFields =
        ["Address Record ID", "Address Type", "Country Code", "State Code", "City Code", "District",
            "Zip Code", "Address Line 1", "Address Line 2", "House Number"];
    private static readonly string[] FamilyFields =
        ["Family Record ID", "Salutation", "First Name *", "Middle Name", "Last Name *", "Relationship", "Gender",
            "Date of Birth", "Blood Group", "Nationality", "Occupation", "Is Nominee", "Is Dependent", "Nominee Percentage"];
    private static readonly string[] BankFields =
        ["Bank Detail ID", "Bank Code *", "Account Holder Name *", "Account Number *", "Account Type",
            "Account Purpose", "Status", "IFSC Code", "Branch Name", "Effective From"];

    private void AddAddresses(PatchRow parent, IEnumerable<PatchRow> rows, Employee employee, Geography? geography,
        List<Mutation> operations, bool separateAddresses)
    {
        var types = new HashSet<AddressType>();
        var flag = parent.Text(EmployeeBulkAddressLayout.SameAsCurrent);
        var sameAsCurrent = separateAddresses && (flag is null
            ? employee.Contact?.SameAsCurrentAddress == true
            : flag.Equals("Yes", StringComparison.OrdinalIgnoreCase) || flag.Equals("True", StringComparison.OrdinalIgnoreCase));
        EmployeeAddressRequest? currentRequest = null;
        foreach (var row in rows)
        {
            var id = row.RecordId("Address Record ID");
            var existing = id.HasValue ? employee.Addresses.SingleOrDefault(x => x.Id == id) :
                employee.Addresses.SingleOrDefault(x => x.AddressType == row.FixedAddressType);
            if (id.HasValue && existing is null)
            {
                row.Error("Address Record ID", "child.not_found", "This address does not belong to the employee.");
                continue;
            }
            var type = row.FixedAddressType ?? row.Enum("Address Type", existing?.AddressType ?? default);
            var typeField = row.FixedAddressType.HasValue ? "Employee Code" : "Address Type";
            if (existing is not null && type != existing.AddressType)
            {
                row.Error(row.FixedAddressType.HasValue ? "Address Record ID" : "Address Type", "child.immutable", "The address ID must belong to this address type.");
                continue;
            }
            if (!types.Add(type) || existing is null && employee.Addresses.Any(x => x.AddressType == type))
                row.Error(typeField, "child.duplicate", "Use only one row per employee and address type. Provide the record ID when using the legacy sheet.");
            if (sameAsCurrent && type == AddressType.Permanent)
            {
                row.Error(typeField, "address.same_as_current_conflict", "Leave Permanent Address empty or choose No on Employees.");
                continue;
            }
            var (country, state, city) = geography!.Resolve(row, existing);
            var request = new EmployeeAddressRequest
            {
                AddressType = type, Country = country, State = state, City = city,
                District = row.Optional("District", existing?.District),
                ZipCode = row.FixedAddressType.HasValue ? row.Identifier("Zip Code", existing?.ZipCode, maxLength: 20) :
                    row.Optional("Zip Code", existing?.ZipCode, 20),
                AddressLine1 = row.Optional("Address Line 1", existing?.AddressLine1, 500),
                AddressLine2 = row.Optional("Address Line 2", existing?.AddressLine2, 500),
                HouseNumber = row.Optional("House Number", existing?.HouseNumber, 50)
            };
            row.Validate(addressValidator, request);
            if (type == AddressType.Current) currentRequest = request;
            if (existing is not null && row.Changes.Count == 0) continue;
            QueueAddress(row, existing, request);
        }

        if (sameAsCurrent && (flag is not null || currentRequest is not null))
        {
            var current = employee.Addresses.SingleOrDefault(address => address.AddressType == AddressType.Current);
            var permanent = employee.Addresses.SingleOrDefault(address => address.AddressType == AddressType.Permanent);
            currentRequest ??= current is null ? null : EmployeeBulkAddressLayout.ToRequest(current);
            if (currentRequest is not null)
            {
                var mirror = EmployeeBulkAddressLayout.Mirror(currentRequest, permanent?.HouseNumber);
                var original = permanent is null ? null : EmployeeBulkAddressLayout.ToRequest(permanent);
                if (original is null || (original.Country, original.State, original.City, original.District, original.ZipCode,
                        original.AddressLine1, original.AddressLine2) != (mirror.Country, mirror.State, mirror.City, mirror.District,
                        mirror.ZipCode, mirror.AddressLine1, mirror.AddressLine2))
                {
                    var contact = employee.Contact;
                    var scopedAddresses = db.EmployeeAddresses.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id);
                    var scopedContact = db.EmployeeContacts.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id);
                    operations.Add(new Mutation("Address", nameof(EmployeeAddress), permanent is null,
                        [new("Permanent Address same as Current Address", null, null)],
                        async (cutoff, ct) => await SameOptionalVersion(scopedContact, contact, cutoff, ct) &&
                            await SameOptionalVersion(scopedAddresses.Where(x => x.AddressType == AddressType.Current), current, cutoff, ct) &&
                            await SameOptionalVersion(scopedAddresses.Where(x => x.AddressType == AddressType.Permanent), permanent, cutoff, ct),
                        async (_, _, ct) => Reference(await addresses.UpsertAsync(employee.Id, mirror, ct), x => x.Id)));
                }
            }
        }

        void QueueAddress(PatchRow row, EmployeeAddress? existing, EmployeeAddressRequest request)
        {
            var type = request.AddressType;
            if (row.FixedAddressType.HasValue)
            {
                var scopedAddresses = db.EmployeeAddresses.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id && x.AddressType == type);
                var scopedContact = db.EmployeeContacts.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id);
                operations.Add(new Mutation("Address", nameof(EmployeeAddress), existing is null,
                    existing is null ? [new(null, null, null)] : row.Changes.ToArray(),
                    async (cutoff, ct) => await SameOptionalVersion(scopedContact, employee.Contact, cutoff, ct) &&
                        await SameOptionalVersion(scopedAddresses, existing, cutoff, ct),
                    async (_, _, ct) => Reference(await addresses.UpsertAsync(employee.Id, request, ct), x => x.Id)));
                return;
            }
            if (existing is null)
            {
                operations.Add(Mutation.Insert("Address", nameof(EmployeeAddress), async ct =>
                {
                    if (await db.EmployeeAddresses.AnyAsync(x => x.TenantId == employee.TenantId &&
                            x.EmployeeId == employee.Id && x.AddressType == type, ct))
                        return Result<Guid>.Conflict("This address type already exists. Provide its record ID instead.");
                    return Reference(await addresses.UpsertAsync(employee.Id, request, ct), x => x.Id);
                }));
            }
            else
            {
                operations.Add(Mutation.Update("Address", nameof(EmployeeAddress), row,
                    (cutoff, ct) => SameVersion(db.EmployeeAddresses.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id), existing, cutoff, ct),
                    async ct => Reference(await addresses.UpsertAsync(employee.Id, request, ct), x => x.Id)));
            }
        }
    }

    private void AddFamily(IEnumerable<PatchRow> rows, Employee employee, List<Mutation> operations)
    {
        var ids = new HashSet<Guid>();
        var names = new HashSet<(string First, string Last, string Relation)>();
        foreach (var row in rows)
        {
            var id = row.RecordId("Family Record ID");
            var existing = id.HasValue ? employee.FamilyMembers.SingleOrDefault(x => x.Id == id) : null;
            if (id is Guid familyId && (existing is null || !ids.Add(familyId)))
            {
                row.Error("Family Record ID", existing is null ? "child.not_found" : "child.duplicate",
                    "Use an ID belonging to this employee, at most once in the workbook.");
                continue;
            }
            var isNominee = row.YesNo("Is Nominee", existing?.IsNominee ?? false);
            var percentage = row.Decimal("Nominee Percentage", existing?.NomineePercentage);
            if (!isNominee && percentage.HasValue)
            {
                if (row.Text("Nominee Percentage") is not null)
                    row.Error("Nominee Percentage", "field.invalid", "A nominee percentage requires Is Nominee to be Yes.");
                else if (row.Text("Is Nominee") is not null && row.Text("Nominee Percentage") is null)
                    row.Error("Nominee Percentage", "field.clear_required", "Use #CLEAR to remove the existing nominee percentage.");
                percentage = null;
            }
            var request = new EmployeeFamilyRequest
            {
                Salutation = row.Optional("Salutation", existing?.Salutation),
                FirstName = row.Required("First Name *", existing?.FirstName ?? ""),
                MiddleName = row.Optional("Middle Name", existing?.MiddleName),
                LastName = row.Required("Last Name *", existing?.LastName ?? ""),
                Relationship = row.Required("Relationship", existing?.Relationship ?? ""),
                Gender = row.Enum("Gender", existing?.Gender ?? Gender.Unspecified),
                DateOfBirth = row.Date("Date of Birth", existing?.DateOfBirth),
                BloodGroup = row.Enum("Blood Group", existing?.BloodGroup ?? BloodGroup.Unspecified),
                Nationality = row.Optional("Nationality", existing?.Nationality),
                Occupation = row.Optional("Occupation", existing?.Occupation),
                IsNominee = isNominee, NomineePercentage = percentage,
                IsDependent = row.YesNo("Is Dependent", existing?.IsDependent ?? false)
            };
            var key = (Key(request.FirstName), Key(request.LastName), Key(request.Relationship));
            if (!names.Add(key) || employee.FamilyMembers.Any(x => x.Id != id &&
                    (Key(x.FirstName), Key(x.LastName), Key(x.Relationship)) == key))
                row.Error("Family Record ID", "child.duplicate", "The family member identity is already present. Use its record ID.");
            if (existing is not null && row.Changes.Count == 0) continue;
            row.Validate(familyValidator, request);
            async Task<Result<Guid>> Write(CancellationToken ct)
            {
                if (await db.EmployeeFamilyMembers.AnyAsync(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id &&
                        x.Id != id && x.FirstName.ToUpper() == key.Item1 && x.LastName.ToUpper() == key.Item2 &&
                        x.Relationship.ToUpper() == key.Item3, ct))
                    return Result<Guid>.Conflict("A matching family member already exists.");
                return Reference(existing is null ? await family.CreateAsync(employee.Id, request, ct)
                    : await family.UpdateAsync(employee.Id, existing.Id, request, ct), x => x.Id);
            }
            operations.Add(existing is null ? Mutation.Insert("Family", nameof(EmployeeFamily), Write)
                : Mutation.Update("Family", nameof(EmployeeFamily), row,
                    (cutoff, ct) => SameVersion(db.EmployeeFamilyMembers.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id), existing, cutoff, ct),
                    Write));
        }
    }

    private void AddBanks(IEnumerable<PatchRow> rows, Employee employee, IReadOnlyDictionary<string, Guid>? bankIds, List<Mutation> operations)
    {
        var ids = new HashSet<Guid>();
        var purposes = new HashSet<AccountPurpose>();
        foreach (var row in rows)
        {
            var id = row.RecordId("Bank Detail ID");
            var existing = id.HasValue ? employee.BankDetails.SingleOrDefault(x => x.Id == id) : null;
            if (id is Guid detailId && (existing is null || !ids.Add(detailId)))
            {
                row.Error("Bank Detail ID", existing is null ? "child.not_found" : "child.duplicate",
                    "Use an ID belonging to this employee, at most once in the workbook.");
                continue;
            }
            if (existing is not null && (!existing.IsActive || existing.Status != BankAccountStatus.Active))
            {
                row.Error("Bank Detail ID", "child.bank_history", "Historical bank records cannot be edited.");
                continue;
            }
            var bankId = existing?.BankId ?? Guid.Empty;
            if (row.Text("Bank Code *") is { } bankCode)
            {
                if (bankIds!.TryGetValue(bankCode, out var selected))
                    bankId = row.Record("Bank Code *", bankId, selected);
                else row.Error("Bank Code *", "master.invalid", "Use an active bank code from this tenant.");
            }
            var account = row.Text("Account Number *");
            if (account == "#CLEAR" || existing is not null && account is not null && account != existing.AccountNumber)
                row.Error("Account Number *", "child.immutable", "Existing account numbers cannot be changed or cleared by bulk update.");
            else if (account is not null && !row.IsText("Account Number *"))
                row.Error("Account Number *", "cell.type", "Account numbers must be stored as text.");
            var request = new EmployeeBankDetailRequest
            {
                BankId = bankId, AccountNumber = existing?.AccountNumber ?? account ?? "",
                AccountHolderName = row.Required("Account Holder Name *", existing?.AccountHolderName ?? ""),
                AccountType = row.Enum("Account Type", existing?.AccountType ?? AccountType.Savings),
                AccountPurpose = row.Enum("Account Purpose", existing?.AccountPurpose ?? AccountPurpose.Salary),
                Status = row.Enum("Status", existing?.Status ?? BankAccountStatus.Active),
                BranchName = row.Optional("Branch Name", existing?.BranchName, 200),
                IfscCode = row.Optional("IFSC Code", existing?.IfscCode, 20),
                EffectiveFrom = row.Date("Effective From", existing?.EffectiveFrom),
                DocumentOfProof = existing?.DocumentOfProof
            };
            if (request.Status != BankAccountStatus.Active)
                row.Error("Status", "child.bank_status", "Use the employee bank form for bank account lifecycle changes.");
            if (!purposes.Add(request.AccountPurpose) || employee.BankDetails.Any(x => x.Id != id &&
                    x.IsActive && x.Status == BankAccountStatus.Active && x.AccountPurpose == request.AccountPurpose))
                row.Error("Account Purpose", "child.duplicate", "The employee already has an active account for this purpose.");
            if (existing is not null && row.Changes.Count == 0) continue;
            row.Validate(bankValidator, request);
            async Task<Result<Guid>> Write(CancellationToken ct) => Reference(existing is null
                ? await banks.CreateAsync(employee.Id, request, ct)
                : await banks.UpdateAsync(employee.Id, existing.Id, request, ct), x => x.Id);
            operations.Add(existing is null ? Mutation.Insert("BankDetail", nameof(EmployeeBankDetail), Write)
                : Mutation.Update("BankDetail", nameof(EmployeeBankDetail), row,
                    (cutoff, ct) => SameVersion(db.EmployeeBankDetails.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id), existing, cutoff, ct),
                    Write));
        }
    }

    private async Task<Geography> LoadGeographyAsync(CancellationToken ct) => new(
        await db.Countries.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct),
        await db.States.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct),
        await db.Cities.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct));

    private sealed class Geography(List<Country> countries, List<State> states, List<City> cities)
    {
        private readonly ILookup<Guid, State> byCountry = states.ToLookup(x => x.CountryId);
        private readonly ILookup<Guid, City> byState = cities.ToLookup(x => x.StateId);

        public (string? Country, string? State, string? City) Resolve(PatchRow row, EmployeeAddress? existing)
        {
            var countryText = row.Text("Country Code");
            var stateText = row.Text("State Code");
            var cityField = row.FixedAddressType.HasValue ? EmployeeBulkAddressLayout.City : "City Code";
            var cityText = row.Text(cityField);
            if (countryText is null && stateText is null && cityText is null)
                return (existing?.Country, existing?.State, existing?.City);

            var country = Match(countries, countryText, existing?.Country, x => x.Code, x => x.Name, "Country Code");
            var state = Match(byCountry[country?.Id ?? Guid.Empty], stateText, existing?.State, x => x.Code, x => x.Name, "State Code");
            var cityName = cityText is null && row.FixedAddressType.HasValue ? existing?.City :
                row.FixedAddressType.HasValue && cityText is not (null or "#CLEAR") && !cities.Any(x => x.Code.Equals(cityText, StringComparison.OrdinalIgnoreCase))
                    ? cityText : Match(byState[state?.Id ?? Guid.Empty], cityText, existing?.City, x => x.Code, x => x.Name, cityField)?.Name;
            return (row.Record("Country Code", existing?.Country, country?.Name),
                row.Record("State Code", existing?.State, state?.Name),
                row.Record(cityField, existing?.City, cityName));

            T? Match<T>(IEnumerable<T> source, string? input, string? current, Func<T, string> code, Func<T, string> name, string field)
                where T : class
            {
                if (input == "#CLEAR" || input is null && current is null) return null;
                var match = source.FirstOrDefault(x => input is null
                    ? string.Equals(name(x), current, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(code(x), input, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    row.Error(field, "master.invalid", "Use an active geography code for the selected parent. Clear dependent fields explicitly if needed.");
                return match;
            }
        }
    }
}
