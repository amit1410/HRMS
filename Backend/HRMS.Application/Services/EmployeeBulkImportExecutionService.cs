using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Security;
using System.Text;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Authorization;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HRMS.Application.Services;

public sealed class EmployeeBulkImportExecutionService(
    IHrmsDbContext db,
    ITenantContext tenant,
    IEmployeeBulkUploadValidationService validation,
    IEmployeeImportPersistenceService persistence,
    IEmployeeImportWorkbookStore workbookStore,
    IEmployeeService employees,
    IEmployeeImportWorkerExecutionContext workerIdentity,
    ILogger<EmployeeBulkImportExecutionService>? logger = null,
    ITenantExecutionContext? executionTenant = null,
    IEmployeeBulkChildImportService? childImport = null,
    EmployeeBulkUpdateService? update = null,
    ICurrentAuthorizationContext? authorization = null,
    TimeProvider? clock = null,
    IDatabaseTransientErrorClassifier? databaseErrors = null) : IEmployeeBulkImportExecutionService
{
    private const int MaximumWorkbookBytes = IEmployeeBulkUploadValidationService.MaximumFileBytes;
    private const int MaximumRowDatabaseRetries = 3;

    public Task<Result<EmployeeBulkImportPreparationDto>> PrepareAsync(Stream workbook, string? fileName, CancellationToken cancellationToken = default) =>
        PrepareAsync(workbook, fileName, EmployeeImportMode.CreateOnly, cancellationToken);

    public async Task<Result<EmployeeBulkImportPreparationDto>> PrepareAsync(Stream workbook, string? fileName, EmployeeImportMode importMode, CancellationToken cancellationToken = default)
    {
        if (!HasTenantUser()) return Result<EmployeeBulkImportPreparationDto>.Unauthorized("Authenticated tenant context is required.");
        if (!Enum.IsDefined(importMode)) return Result<EmployeeBulkImportPreparationDto>.Invalid("importMode", "Import mode is not supported.");
        if (!CanRequestMode(importMode))
            return Result<EmployeeBulkImportPreparationDto>.Forbidden("The required employee import permissions are missing.");
        var bytes = await ReadBoundedAsync(workbook, cancellationToken);
        if (bytes is null) return Result<EmployeeBulkImportPreparationDto>.Invalid("file", "Workbook is empty or exceeds the 10 MB limit.");
        var workbookHash = Convert.ToHexString(SHA256.HashData(bytes));
        var existing = await persistence.FindByWorkbookHashAsync(workbookHash, cancellationToken);
        if (!existing.Succeeded)
            return Result<EmployeeBulkImportPreparationDto>.Failure(existing.Status, existing.Message, existing.Errors);
        var operation = existing.Value;
        if (operation is not null && (operation.ImportMode != importMode ||
                operation.State is not (EmployeeImportOperationState.ArtifactPending or EmployeeImportOperationState.Prepared)))
        {
            return Result<EmployeeBulkImportPreparationDto>.Conflict(
                "This workbook already has an active or accepted import operation.",
                [new ValidationError("existingOperationId", operation.Id.ToString("D"))]);
        }
        var validationStartedAt = importMode != EmployeeImportMode.CreateOnly
            ? (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime : (DateTime?)null;
        IReadOnlyDictionary<int, Guid>? upsertTargets = null;
        int totalRows;
        {
            if (importMode == EmployeeImportMode.Upsert && operation is not null)
                upsertTargets = await db.EmployeeImportRows.AsNoTracking()
                    .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operation.Id && x.PreparedTargetEmployeeId != null)
                    .ToDictionaryAsync(x => x.ExcelRowNumber, x => x.PreparedTargetEmployeeId!.Value, cancellationToken);
            var validationResult = await ValidateAsync(bytes, importMode, cancellationToken, upsertTargets);
            if (!validationResult.Succeeded) return Result<EmployeeBulkImportPreparationDto>.Failure(validationResult.Status, validationResult.Message, validationResult.Errors);
            var validated = validationResult.Value!;
            if (validated.Preview.TotalRows == 0 || validated.Preview.InvalidRows != 0 || validated.ExecutableRowCount != validated.Preview.TotalRows)
                return Result<EmployeeBulkImportPreparationDto>.Invalid("workbook", "The workbook has validation errors and cannot be prepared.");
            totalRows = validated.Preview.TotalRows;
            if (importMode == EmployeeImportMode.UpdateOnly && operation is not null)
            {
                var savedTargets = await db.EmployeeImportRows.AsNoTracking()
                    .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operation.Id && x.PreparedTargetEmployeeId != null)
                    .Select(x => new { x.ExcelRowNumber, x.PreparedTargetEmployeeId }).ToListAsync(cancellationToken);
                if (savedTargets.Any(x => validated.UpdateRows?.GetValueOrDefault(x.ExcelRowNumber)?.EmployeeId != x.PreparedTargetEmployeeId))
                    return Result<EmployeeBulkImportPreparationDto>.Conflict("An employee code identifies a different employee since preparation. Prepare a fresh workbook.");
            }
            if (importMode != EmployeeImportMode.CreateOnly && upsertTargets is null)
                upsertTargets = validated.UpdateRows?.ToDictionary(x => x.Key, x => x.Value.EmployeeId) ?? [];
        }

        var confirmationToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(confirmationToken)));
        var preparationLeaseId = Guid.NewGuid();
        var prepared = await persistence.BeginPreparationAsync(workbookHash, tokenHash, totalRows,
            preparationLeaseId, fileName, importMode, cancellationToken, validationStartedAt, upsertTargets);
        if (!prepared.Succeeded && prepared.Status == ResultStatus.Conflict)
            prepared = await persistence.ResumePreparationAsync(workbookHash, tokenHash, preparationLeaseId, cancellationToken, importMode);
        if (!prepared.Succeeded) return Result<EmployeeBulkImportPreparationDto>.Failure(prepared.Status, prepared.Message, prepared.Errors);
        var operationId = prepared.Value!.Id;
        var failurePhase = "availability-check";
        try
        {
            var available = await workbookStore.IsAvailableAsync(operationId, cancellationToken);
            if (!available)
            {
                failurePhase = "artifact-write";
                await using var source = new MemoryStream(bytes, writable: false);
                await workbookStore.SaveAsync(operationId, source, workbookHash, cancellationToken);
            }
            failurePhase = "artifact-read-back";
            await using var stored = await workbookStore.OpenReadAsync(operationId, workbookHash, cancellationToken)
                ?? throw new InvalidDataException("Prepared workbook artifact is unavailable.");
            var verifiedBytes = await ReadBoundedAsync(stored, cancellationToken)
                ?? throw new InvalidDataException("Prepared workbook artifact is empty or exceeds the size limit.");
            failurePhase = "artifact-hash-verification";
            if (!FixedTextEquals(workbookHash, Convert.ToHexString(SHA256.HashData(verifiedBytes))))
                throw new InvalidDataException("Prepared workbook artifact verification failed.");
            failurePhase = "preparation-completion";
            var completed = await persistence.CompletePreparationAsync(operationId, preparationLeaseId,
                $"Prepared {totalRows} valid employee rows.", cancellationToken);
            if (!completed.Succeeded)
            {
                logger?.LogWarning("Employee import artifact is verified, but preparation completion was rejected with {CompletionStatus}; operation {OperationId} remains recoverable.",
                    completed.Status, operationId);
                await TryReleasePreparationLeaseAsync(operationId, preparationLeaseId);
                return Result<EmployeeBulkImportPreparationDto>.Failure(completed.Status, completed.Message, completed.Errors);
            }
        }
        catch (OperationCanceledException)
        {
            await TryReleasePreparationLeaseAsync(operationId, preparationLeaseId);
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "Employee import preparation failed during {FailurePhase}; operation {OperationId} remains recoverable.",
                failurePhase, operationId);
            await TryReleasePreparationLeaseAsync(operationId, preparationLeaseId);
            return Result<EmployeeBulkImportPreparationDto>.Failure(ResultStatus.Conflict,
                "Workbook storage or verification failed. Retry preparation with the same workbook after service recovery.");
        }
        return Result<EmployeeBulkImportPreparationDto>.Success(new(operationId, confirmationToken, totalRows,
            $"Prepared {totalRows} valid employee rows. Confirm using the original workbook and one-use token.", importMode.ToString()));
    }

    public async Task<Result<EmployeeBulkImportAcceptedDto>> ConfirmAsync(Guid operationId, string confirmationToken, CancellationToken cancellationToken = default)
    {
        if (!HasTenantUser()) return Result<EmployeeBulkImportAcceptedDto>.Unauthorized("Authenticated tenant context is required.");
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(confirmationToken))
            return Result<EmployeeBulkImportAcceptedDto>.Invalid("confirmation", "Operation ID and confirmation token are required.");
        var operationResult = await persistence.GetAsync(operationId, cancellationToken);
        if (!operationResult.Succeeded) return Result<EmployeeBulkImportAcceptedDto>.Failure(operationResult.Status, operationResult.Message, operationResult.Errors);
        var operation = operationResult.Value!;
        if (operation.InitiatedByUserId != tenant.UserId)
            return Result<EmployeeBulkImportAcceptedDto>.Forbidden("Only the user who prepared this import may confirm it.");
        if (!Enum.IsDefined(operation.ImportMode))
            return Result<EmployeeBulkImportAcceptedDto>.Invalid("importMode", "This import mode cannot be confirmed.");
        if (!CanRequestMode(operation.ImportMode))
            return Result<EmployeeBulkImportAcceptedDto>.Forbidden("The required employee import permissions are missing.");
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(confirmationToken)));
        if (!FixedTextEquals(operation.ConfirmationTokenHash, tokenHash))
            return Result<EmployeeBulkImportAcceptedDto>.Conflict("Import operation is already accepted or the confirmation claim is invalid.");

        try
        {
            await using var stored = await workbookStore.OpenReadAsync(operationId, operation.WorkbookSha256, cancellationToken);
            if (stored is null) return Result<EmployeeBulkImportAcceptedDto>.Conflict("The prepared workbook artifact is unavailable.");
            var bytes = await ReadBoundedAsync(stored, cancellationToken);
            if (bytes is null || !FixedTextEquals(operation.WorkbookSha256, Convert.ToHexString(SHA256.HashData(bytes))))
                return Result<EmployeeBulkImportAcceptedDto>.Conflict("The prepared workbook artifact could not be verified.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return Result<EmployeeBulkImportAcceptedDto>.Conflict("The prepared workbook artifact is unavailable or could not be verified.");
        }

        var queued = await persistence.EnqueueAsync(operationId, tokenHash, cancellationToken);
        if (!queued.Succeeded)
            return Result<EmployeeBulkImportAcceptedDto>.Failure(queued.Status, queued.Message, queued.Errors);
        return Result<EmployeeBulkImportAcceptedDto>.Success(new(operationId, EmployeeImportOperationState.Queued.ToString(),
            $"/api/employees/bulk-upload/{operationId:D}"), "Import accepted for background processing.");
    }

    public async Task<Result<EmployeeBulkImportStatusDto>> GetStatusAsync(Guid operationId, int resultPage = 1, int resultPageSize = 10_000, CancellationToken cancellationToken = default)
    {
        if (!HasTenantUser()) return Result<EmployeeBulkImportStatusDto>.Unauthorized("Authenticated tenant context is required.");
        if (resultPage < 1 || resultPageSize is < 1 or > 10_000)
            return Result<EmployeeBulkImportStatusDto>.Invalid("pagination", "Result page must be positive and page size must be between 1 and 10,000.");
        var found = await persistence.GetAsync(operationId, cancellationToken);
        if (!found.Succeeded) return Result<EmployeeBulkImportStatusDto>.Failure(found.Status, found.Message, found.Errors);
        var operation = found.Value!;
        var rowQuery = db.EmployeeImportRows.AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operationId)
            .OrderBy(x => x.ExcelRowNumber);
        var resultTotalRows = await rowQuery.CountAsync(cancellationToken);
        var resultTotalPages = (int)Math.Ceiling(resultTotalRows / (double)resultPageSize);
        var rowEntities = await rowQuery.Skip((resultPage - 1) * resultPageSize).Take(resultPageSize).ToListAsync(cancellationToken);
        var hasUpdates = operation.ImportMode != EmployeeImportMode.CreateOnly;
        var changedEmployees = hasUpdates
            ? await db.EmployeeAuditLogs.AsNoTracking()
                .Where(x => x.TenantId == operation.TenantId && x.ImportBatchId == operationId)
                .Select(x => x.EmployeeId).Distinct().ToListAsync(cancellationToken)
            : [];
        var changes = changedEmployees.ToHashSet();
        var rows = rowEntities.Select(x => new EmployeeBulkImportRowResultDto(x.ExcelRowNumber, x.Status.ToString(), x.EmployeeCode,
            x.ErrorCode, x.SanitizedErrorMessage,
            hasUpdates && x.Status == EmployeeImportRowStatus.Succeeded && x.EmployeeId is Guid id
                ? operation.ImportMode == EmployeeImportMode.Upsert && x.PreparedTargetEmployeeId is null ? "Create"
                    : changes.Contains(id) ? "Update" : "Unchanged"
                : null)).ToList();
        var lastUpdatedAtUtc = new DateTime?[] { operation.PreparedAtUtc, operation.ConfirmedAtUtc, operation.StartedAtUtc, operation.CompletedAtUtc }
            .Concat(rowEntities.SelectMany(x => new[] { x.ProcessingStartedAtUtc, x.ProcessingCompletedAtUtc }))
            .Max()!.Value;
        return Result<EmployeeBulkImportStatusDto>.Success(new(operationId, operation.State.ToString(), operation.TotalRows,
            operation.SucceededRows, operation.FailedRows, operation.SkippedRows, operation.StartedAtUtc,
            operation.CompletedAtUtc, lastUpdatedAtUtc, operation.SanitizedSummary, rows,
            resultPage, resultPageSize, resultTotalRows, resultTotalPages, operation.ImportMode.ToString()));
    }

    public async Task<Result<EmployeeBulkImportHistoryDto>> GetHistoryAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        if (!HasTenantUser()) return Result<EmployeeBulkImportHistoryDto>.Unauthorized("Authenticated tenant context is required.");
        if (page < 1 || pageSize is < 1 or > 100)
            return Result<EmployeeBulkImportHistoryDto>.Invalid("pagination", "Page must be positive and page size must be between 1 and 100.");

        var query = db.EmployeeImportOperations.AsNoTracking().Where(x => x.TenantId == tenant.TenantId);
        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query.OrderByDescending(x => x.PreparedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new EmployeeBulkImportHistoryItemDto(x.Id, x.State.ToString(), x.TotalRows,
                x.SucceededRows, x.FailedRows, x.SkippedRows, x.PreparedAtUtc, x.CompletedAtUtc, x.SanitizedSummary, x.ImportMode.ToString()))
            .ToListAsync(cancellationToken);
        var totalPages = (int)Math.Ceiling(totalCount / (double)pageSize);
        return Result<EmployeeBulkImportHistoryDto>.Success(new(items, page, pageSize, totalCount, totalPages));
    }

    public async Task<Result<EmployeeBulkImportFailedRowsExport>> ExportFailedRowsAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        if (!HasTenantUser()) return Result<EmployeeBulkImportFailedRowsExport>.Unauthorized("Authenticated tenant context is required.");
        var found = await persistence.GetAsync(operationId, cancellationToken);
        if (!found.Succeeded) return Result<EmployeeBulkImportFailedRowsExport>.Failure(found.Status, found.Message, found.Errors);

        var rows = await db.EmployeeImportRows.AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operationId && x.Status == EmployeeImportRowStatus.Failed)
            .OrderBy(x => x.ExcelRowNumber)
            .ToListAsync(cancellationToken);
        var csv = new CsvBuilder("Excel Row", "Status", "Employee Code", "Error Code", "Message");
        foreach (var row in rows)
            csv.AppendRow(row.ExcelRowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Status.ToString(),
                row.EmployeeCode, row.ErrorCode, row.SanitizedErrorMessage);
        return Result<EmployeeBulkImportFailedRowsExport>.Success(new(csv.ToUtf8Bytes(),
            $"employee-import-{operationId:D}-failed-rows.csv", rows.Count));
    }

    public async Task<bool> ProcessQueuedOperationAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty || tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty) return false;
        logger?.LogWarning("EmployeeImportF1Checkpoint=operation_claim_attempted");
        var leaseId = Guid.NewGuid();
        var claim = await persistence.ClaimQueuedOperationAsync(operationId, leaseId, cancellationToken);
        if (!claim.Succeeded || claim.Value is null)
        {
            logger?.LogWarning("EmployeeImportF1Checkpoint=operation_claim_not_acquired; ReasonCode={ReasonCode}",
                claim.Status.ToString());
            return false;
        }
        logger?.LogWarning("EmployeeImportF1Checkpoint=operation_claim_succeeded");
        await ProcessClaimedOperationAsync(claim.Value, leaseId, cancellationToken);
        return true;
    }

    private async Task ProcessClaimedOperationAsync(HRMS.Domain.Entities.EmployeeImportOperation claimed, Guid leaseId, CancellationToken cancellationToken)
    {
        if (tenant.TenantId is Guid tenantId)
            executionTenant?.Use(tenantId, claimed.InitiatedByUserId);
        try
        {
            var canChangeEmployment = update is not null &&
                await update.CanExecuteEmploymentAsync(claimed.TenantId, claimed.InitiatedByUserId, cancellationToken);
            workerIdentity.Activate(claimed.InitiatedByUserId, canChangeEmployment);
            byte[] bytes;
            try
            {
                await using var artifact = await workbookStore.OpenReadAsync(claimed.Id, claimed.WorkbookSha256, cancellationToken);
                if (artifact is null) throw new InvalidDataException("The stored workbook is unavailable.");
                bytes = await ReadBoundedAsync(artifact, cancellationToken)
                    ?? throw new InvalidDataException("The stored workbook is empty or exceeds the configured limit.");
                if (!FixedTextEquals(claimed.WorkbookSha256, Convert.ToHexString(SHA256.HashData(bytes))))
                    throw new InvalidDataException("The stored workbook identity does not match the operation.");
            }
            catch (OperationCanceledException) { throw; }
            catch (InvalidDataException)
            {
                await FinalizeUnprocessableOperationAsync(claimed.Id, leaseId, "workbook.unavailable",
                    "The stored workbook could not be verified; no employees were created.", cancellationToken);
                return;
            }

            var current = await persistence.GetAsync(claimed.Id, cancellationToken);
            if (!current.Succeeded) return;
            if (current.Value!.State == EmployeeImportOperationState.Claimed)
            {
                var processing = await persistence.TransitionClaimedAsync(claimed.Id, leaseId, EmployeeImportOperationState.Processing,
                    "Import processing started.", cancellationToken);
                if (!processing.Succeeded) return;
            }
            var isUpsert = claimed.ImportMode == EmployeeImportMode.Upsert;
            var hasUpdates = claimed.ImportMode != EmployeeImportMode.CreateOnly;
            if (!Enum.IsDefined(claimed.ImportMode))
            {
                await FinalizeUnprocessableOperationAsync(claimed.Id, leaseId, "import_mode.unsupported",
                    "This import mode cannot be processed.", cancellationToken);
                return;
            }
            if (hasUpdates && (update is null || !await update.CanExecuteUpdateAsync(claimed.TenantId, claimed.InitiatedByUserId, claimed.ImportMode, cancellationToken)))
            {
                await FinalizeUnprocessableOperationAsync(claimed.Id, leaseId, "authorization.update_denied",
                    "The initiating user no longer has the required permissions for this import mode.", cancellationToken);
                return;
            }

            var rows = await db.EmployeeImportRows.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenant.TenantId && x.OperationId == claimed.Id)
                .OrderBy(x => x.ExcelRowNumber).ToListAsync(cancellationToken);
            var rowsToProcess = rows.Where(x => x.Status is EmployeeImportRowStatus.Pending or EmployeeImportRowStatus.Processing)
                .Select(x => x.ExcelRowNumber).ToHashSet();
            var expectedTargets = isUpsert
                ? rows.Where(x => x.PreparedTargetEmployeeId.HasValue).ToDictionary(x => x.ExcelRowNumber, x => x.PreparedTargetEmployeeId!.Value)
                : null;
            var validationResult = await ValidateAsync(bytes, claimed.ImportMode, cancellationToken, expectedTargets);
            var currentValidationInvalid = validationResult.Succeeded &&
                (validationResult.Value!.Preview.TotalRows == 0 ||
                 !hasUpdates && (validationResult.Value.Preview.Rows.Any(x => rowsToProcess.Contains(x.RowNumber) && x.Status == "Invalid") ||
                 validationResult.Value.ValidatedRows.Count(x => rowsToProcess.Contains(x.ExcelRowNumber)) != rowsToProcess.Count));
            if (!validationResult.Succeeded || currentValidationInvalid)
            {
                await FinalizeUnprocessableOperationAsync(claimed.Id, leaseId, "validation.changed",
                    "Current tenant data no longer validates this workbook; no employees were created.", cancellationToken);
                return;
            }

            var currentValidation = validationResult.Value!;
            var rowsByNumber = currentValidation.ValidatedRows.ToDictionary(x => x.ExcelRowNumber);
            var rowIssues = hasUpdates ? currentValidation.Preview.Rows.ToDictionary(x => x.RowNumber) : null;
            var retryRowIndex = -1;
            var retryAttempts = 0;
            for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                var row = rows[rowIndex];
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (row.Status is EmployeeImportRowStatus.Succeeded or EmployeeImportRowStatus.Failed or EmployeeImportRowStatus.Skipped) continue;
                    db.ClearChangeTracker();
                    var renewed = await persistence.RenewClaimAsync(claimed.Id, leaseId, cancellationToken);
                    if (!renewed.Succeeded) return;
                    var freshRowStatus = await db.EmployeeImportRows.IgnoreQueryFilters().AsNoTracking()
                        .Where(x => x.TenantId == tenant.TenantId && x.OperationId == claimed.Id && x.ExcelRowNumber == row.ExcelRowNumber)
                        .Select(x => x.Status).SingleAsync(cancellationToken);
                    if (freshRowStatus is EmployeeImportRowStatus.Succeeded or EmployeeImportRowStatus.Failed or EmployeeImportRowStatus.Skipped)
                        continue;
                    if (freshRowStatus == EmployeeImportRowStatus.Processing)
                    {
                        var recovered = await persistence.RecoverAbandonedClaimedRowAsync(claimed.Id, row.ExcelRowNumber, leaseId, cancellationToken);
                        if (!recovered.Succeeded) return;
                    }
                    var started = await persistence.StartClaimedRowAsync(claimed.Id, row.ExcelRowNumber, leaseId, cancellationToken);
                    if (!started.Succeeded) return;
                    logger?.LogWarning("EmployeeImportF1Checkpoint=row_processing_started");
                    var updateRow = currentValidation.UpdateRows?.GetValueOrDefault(row.ExcelRowNumber);
                    var createRow = rowsByNumber.GetValueOrDefault(row.ExcelRowNumber);
                    if (row.PreparedTargetEmployeeId is Guid preparedEmployeeId && updateRow is not null &&
                        updateRow.EmployeeId != preparedEmployeeId)
                    {
                        var rejected = await persistence.FailClaimedRowAsync(claimed.Id, row.ExcelRowNumber, leaseId,
                            "employee.concurrent_change", "This code identifies a different employee since preparation. Prepare a fresh workbook.",
                            cancellationToken: cancellationToken);
                        if (!rejected.Succeeded) return;
                        continue;
                    }
                    var employmentDenied = !canChangeEmployment &&
                        (updateRow?.RequiresEmploymentChange == true || createRow?.Supplement?.RequiresEmploymentChange == true);
                    if (employmentDenied || updateRow is null && createRow is null)
                    {
                        var issue = rowIssues?.GetValueOrDefault(row.ExcelRowNumber)?.Issues.FirstOrDefault();
                        var invalid = await persistence.FailClaimedRowAsync(claimed.Id, row.ExcelRowNumber, leaseId,
                            employmentDenied ? "authorization.employment_denied" : issue?.ErrorCode ?? "validation.changed",
                            employmentDenied ? "The initiating user no longer has Employment History Change permission." : issue?.Message ?? "The row is no longer valid.",
                            cancellationToken: cancellationToken);
                        if (!invalid.Succeeded) return;
                        continue;
                    }

                    Result<EmployeeDto>? creation = null;
                    var runtimeFailed = false;
                    var ownershipLost = false;
                    Exception? onboardingException = null;
                    var failureStage = "transaction_begin";
                    try
                    {
                        await db.CreateExecutionStrategy().ExecuteAsync(async operationToken =>
                        {
                            db.ClearChangeTracker();
                            creation = null;
                            runtimeFailed = false;
                            ownershipLost = false;
                            onboardingException = null;
                            failureStage = "transaction_begin";
                            await using var transaction = await db.BeginTransactionAsync(IsolationLevel.Serializable, operationToken);
                            failureStage = "commit_state_check";
                            var alreadyCommitted = await db.EmployeeImportRows.IgnoreQueryFilters().AsNoTracking()
                                .AnyAsync(x => x.TenantId == tenant.TenantId && x.OperationId == claimed.Id &&
                                               x.ExcelRowNumber == row.ExcelRowNumber && x.Status == EmployeeImportRowStatus.Succeeded,
                                    operationToken);
                            if (alreadyCommitted)
                            {
                                await transaction.RollbackAsync(CancellationToken.None);
                                return;
                            }

                            Guid employeeId;
                            string? employeeCode;
                            if (updateRow is not null)
                            {
                                failureStage = "employee_update";
                                var outcome = await updateRow.ApplyAsync(claimed.Id, claimed.InitiatedByUserId, claimed.PreparedAtUtc, operationToken);
                                if (!outcome.Succeeded)
                                {
                                    creation = Result<EmployeeDto>.Failure(outcome.Status, outcome.Message, outcome.Errors);
                                    await transaction.RollbackAsync(CancellationToken.None);
                                    runtimeFailed = true;
                                    return;
                                }
                                employeeId = updateRow.EmployeeId;
                                employeeCode = updateRow.EmployeeCode;
                            }
                            else
                            {
                                if (isUpsert)
                                {
                                    failureStage = "upsert_target_check";
                                    var key = createRow!.Request.InitialEmployment.EmployeeCode!.ToUpperInvariant();
                                    if (await db.Employees.AsNoTracking().AnyAsync(x => x.TenantId == claimed.TenantId &&
                                            x.EmployeeCode != null && x.EmployeeCode.ToUpper() == key, operationToken))
                                    {
                                        creation = Result<EmployeeDto>.Invalid("Employee Code", "This code is now in use. Prepare a fresh workbook.");
                                        await transaction.RollbackAsync(CancellationToken.None);
                                        runtimeFailed = true;
                                        return;
                                    }
                                }
                                failureStage = "employee_onboarding";
                                creation = await employees.CreateOnboardingWithinTransactionAsync(createRow!.Request,
                                    claimed.InitiatedByUserId.ToString("D"), claimed.Id, transaction, operationToken, canEditSensitive: true);
                                if (!creation.Succeeded)
                                {
                                    logger?.LogError(
                                        "Employee import onboarding result was rejected. Status={Status}; Message={Message}; TenantResolved={TenantResolved}; WorkerIdentityActive={WorkerIdentityActive}",
                                        creation.Status, creation.Message, tenant.TenantId.HasValue, workerIdentity.IsActive);
                                    await transaction.RollbackAsync(CancellationToken.None);
                                    runtimeFailed = true;
                                    return;
                                }
                                employeeId = creation.Value!.Id;
                                employeeCode = creation.Value.EmployeeCode;
                            }
                            if (createRow is not null && (isUpsert || currentValidation.ChildData is not null))
                            {
                                failureStage = "employee_child_records";
                                if (childImport is null || currentValidation.ChildData is null)
                                    throw new InvalidOperationException("The child import service is unavailable.");
                                var childResult = await childImport.PersistCreateOnlyAsync(
                                    employeeId, employeeCode!, currentValidation.ChildData, operationToken, isUpsert ? claimed.Id : null);
                                if (!childResult.Succeeded)
                                {
                                    creation = Result<EmployeeDto>.Failure(childResult.Status, childResult.Message, childResult.Errors);
                                    await transaction.RollbackAsync(CancellationToken.None);
                                    runtimeFailed = true;
                                    return;
                                }
                            }
                            if (createRow?.Supplement is { } supplement)
                            {
                                failureStage = "employee_supplement";
                                var result = await supplement.ApplyAsync(employeeId, employeeCode!, claimed.Id, claimed.InitiatedByUserId, operationToken);
                                if (!result.Succeeded)
                                {
                                    creation = Result<EmployeeDto>.Failure(result.Status, result.Message, result.Errors);
                                    await transaction.RollbackAsync(CancellationToken.None);
                                    runtimeFailed = true;
                                    return;
                                }
                            }
                            failureStage = "claim_renewal";
                            var renewedInTransaction = await persistence.RenewClaimAsync(claimed.Id, leaseId, operationToken);
                            if (!renewedInTransaction.Succeeded)
                            {
                                await transaction.RollbackAsync(CancellationToken.None);
                                ownershipLost = true;
                                return;
                            }
                            failureStage = "row_completion";
                            var completed = await persistence.CompleteRowWithinTransactionAsync(claimed.Id, row.ExcelRowNumber,
                                employeeId, employeeCode, leaseId, transaction, operationToken);
                            if (!completed.Succeeded)
                            {
                                await transaction.RollbackAsync(CancellationToken.None);
                                ownershipLost = true;
                                return;
                            }
                            failureStage = "transaction_commit";
                            try
                            {
                                await transaction.CommitAsync(operationToken);
                            }
                            catch (DbException exception)
                            {
                                throw new UnconfirmedImportCommitException(exception);
                            }
                        }, cancellationToken);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception) when (!IsRetryableDatabaseFailure(exception))
                    {
                        onboardingException = exception;
                        runtimeFailed = true;
                    }

                    if (ownershipLost) return;
                    if (runtimeFailed)
                    {
                        var errorCategory = onboardingException is null
                            ? $"result_{creation?.Status.ToString().ToLowerInvariant() ?? "unknown"}"
                            : GetSafeErrorCategory(onboardingException);
                        var failureStatus = onboardingException is null
                            ? creation?.Status.ToString() ?? "Unknown"
                            : "Exception";
                        var failureFields = GetSafeFailureFields(creation?.Errors);
                        logger?.LogError(
                            "Employee import row onboarding failed. Operation {OperationId}, Excel row {ExcelRowNumber}, stage {FailureStage}, failure status {FailureStatus}, failure fields {FailureFields}, exception type {ExceptionType}, error category {ErrorCategory}.",
                            claimed.Id,
                            row.ExcelRowNumber,
                            failureStage,
                            failureStatus,
                            failureFields,
                            onboardingException?.GetType().Name ?? "None",
                            errorCategory);
                        if (onboardingException is not null && IsCriticalInfrastructureFailure(onboardingException))
                        {
                            await FinalizeUnprocessableOperationAsync(claimed.Id, leaseId, "employee.infrastructure_failure",
                                "Import processing stopped because a required infrastructure service could not complete safely. Resolve the infrastructure issue before authorized recovery.",
                                CancellationToken.None);
                            return;
                        }
                        db.ClearChangeTracker();
                        var failure = BuildSafeRowFailure(creation, onboardingException);
                        var failed = await persistence.FailClaimedRowAsync(claimed.Id, row.ExcelRowNumber, leaseId,
                            failure.ErrorCode, failure.Message,
                            updateRow?.EmployeeCode ?? createRow?.Request.InitialEmployment.EmployeeCode,
                            CancellationToken.None);
                        if (!failed.Succeeded) return;
                        continue;
                    }
                }
                catch (Exception exception) when (IsRetryableDatabaseFailure(exception))
                {
                    if (retryRowIndex != rowIndex)
                    {
                        retryRowIndex = rowIndex;
                        retryAttempts = 0;
                    }
                    if (++retryAttempts > MaximumRowDatabaseRetries)
                        throw;

                    logger?.LogWarning(
                        "Employee import will retry a database failure. Operation {OperationId}, Excel row {ExcelRowNumber}, attempt {RetryAttempt}, exception type {ExceptionType}.",
                        claimed.Id, row.ExcelRowNumber, retryAttempts, exception.GetType().Name);
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * retryAttempts), cancellationToken);
                    rowIndex--;
                }
            }

            await FinalizeFromRowOutcomesAsync(claimed.Id, leaseId, cancellationToken);
        }
        finally
        {
            workerIdentity.Deactivate();
        }
    }

    private static string GetSafeErrorCategory(Exception exception) => exception switch
    {
        DbUpdateConcurrencyException => "database_concurrency",
        DbUpdateException => "database_update",
        TimeoutException => "timeout",
        InvalidDataException => "invalid_data",
        ArgumentException => "invalid_argument",
        InvalidOperationException => "invalid_operation",
        _ => "unhandled_exception"
    };

    private bool IsRetryableDatabaseFailure(Exception exception)
    {
        if (databaseErrors is not null &&
            (databaseErrors.IsDeadlock(exception) || databaseErrors.IsCommandTimeout(exception))) return true;
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is TimeoutException or UnconfirmedImportCommitException or DbException { IsTransient: true })
                return true;
        return false;
    }

    private sealed class UnconfirmedImportCommitException(DbException cause)
        : Exception("The database did not confirm the import row commit.", cause);

    private static bool IsCriticalInfrastructureFailure(Exception exception)
    {
        // EF wraps row-scoped uniqueness/relationship violations in DbUpdateException. Those remain
        // recoverable row failures; only an unwrapped provider/storage failure stops the operation.
        if (exception is DbUpdateConcurrencyException or DbUpdateException) return false;
        return exception switch
        {
            TimeoutException or IOException or UnauthorizedAccessException or SecurityException or DbException => true,
            _ when exception.InnerException is not null => IsCriticalInfrastructureFailure(exception.InnerException),
            _ => false
        };
    }

    private static (string ErrorCode, string Message) BuildSafeRowFailure(Result<EmployeeDto>? creation, Exception? exception)
    {
        if (exception is not null)
        {
            var code = exception switch
            {
                DbUpdateConcurrencyException => "employee.concurrent_change",
                DbUpdateException => "employee.constraint_conflict",
                TimeoutException => "employee.infrastructure_timeout",
                InvalidDataException => "employee.invalid_data",
                ArgumentException => "employee.invalid_argument",
                _ => "employee.create_failed"
            };
            var message = code switch
            {
                "employee.concurrent_change" => "The row changed while it was being onboarded. Revalidate the workbook and retry this row.",
                "employee.constraint_conflict" => "A uniqueness or relationship constraint rejected this row. Check employee identifiers, codes and master-data references.",
                "employee.infrastructure_timeout" => "The row could not be completed before the database timeout. Retry after the database is healthy.",
                "employee.invalid_data" => "The row contains data that the onboarding rules rejected. Correct the reported fields and revalidate.",
                "employee.invalid_argument" => "One or more row values are not in an accepted format. Correct the reported fields and revalidate.",
                _ => "Employee onboarding failed and was rolled back. Correct the row or current tenant data before retrying."
            };
            return (code, message);
        }

        var error = creation?.Errors?.FirstOrDefault(error => !string.IsNullOrWhiteSpace(error.Field) || !string.IsNullOrWhiteSpace(error.Message));
        if (error is null) return ("employee.create_failed", "Employee onboarding failed and was rolled back. Correct the row or current tenant data before retrying.");
        var field = NormalizeSafeField(error.Field);
        var messageText = NormalizeSafeMessage(error.Message);
        return ($"employee.validation.{field}", $"{field}: {messageText} Correct the field and revalidate the workbook.");
    }

    private static string NormalizeSafeField(string? field)
    {
        var value = new string((field ?? "row").Where(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or ' ').Take(64).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(value) ? "Row" : value;
    }

    private static string NormalizeSafeMessage(string? message)
    {
        var value = string.IsNullOrWhiteSpace(message) ? "The value does not satisfy the onboarding rules." : message.Trim();
        value = System.Text.RegularExpressions.Regex.Replace(value, @"(?i)(?<![A-Z0-9])[A-Z]{5}[0-9]{4}[A-Z](?![A-Z0-9])|(?<![0-9])[0-9]{12}(?![0-9])|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}|(?<![A-Z0-9])\+?[0-9][0-9\s().-]{6,}[0-9](?![A-Z0-9])", "[masked]");
        value = System.Text.RegularExpressions.Regex.Replace(value, "[\\r\\n\\t]+", " ").Trim();
        return value.Length <= 300 ? value : value[..300];
    }

    private static string GetSafeFailureFields(IReadOnlyList<ValidationError>? errors)
    {
        if (errors is null || errors.Count == 0) return "none";
        var fields = errors
            .Select(error => error.Field)
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => new string(field.Where(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.')
                .Take(64).ToArray()))
            .Where(field => field.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(field => field, StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        return fields.Length == 0 ? "none" : string.Join(',', fields);
    }

    private async Task FinalizeUnprocessableOperationAsync(Guid operationId, Guid leaseId, string errorCode, string message, CancellationToken cancellationToken)
    {
        var current = await persistence.GetAsync(operationId, cancellationToken);
        if (!current.Succeeded) return;
        if (current.Value!.State == EmployeeImportOperationState.Claimed)
        {
            var processing = await persistence.TransitionClaimedAsync(operationId, leaseId, EmployeeImportOperationState.Processing, cancellationToken: cancellationToken);
            if (!processing.Succeeded) return;
        }
        var pending = await db.EmployeeImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operationId &&
                        (x.Status == EmployeeImportRowStatus.Pending || x.Status == EmployeeImportRowStatus.Processing))
            .OrderBy(x => x.ExcelRowNumber).Select(x => new { x.ExcelRowNumber, x.Status }).ToListAsync(cancellationToken);
        foreach (var row in pending)
        {
            if (row.Status == EmployeeImportRowStatus.Processing)
                await persistence.RecoverAbandonedClaimedRowAsync(operationId, row.ExcelRowNumber, leaseId, cancellationToken);
            await persistence.SkipClaimedRowAsync(operationId, row.ExcelRowNumber, leaseId, errorCode, message, cancellationToken);
        }
        await persistence.TransitionClaimedAsync(operationId, leaseId, EmployeeImportOperationState.Failed, message, cancellationToken);
    }

    private async Task FinalizeFromRowOutcomesAsync(Guid operationId, Guid leaseId, CancellationToken cancellationToken)
    {
        var finalRows = await db.EmployeeImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operationId)
            .OrderBy(x => x.ExcelRowNumber).ToListAsync(cancellationToken);
        var current = await persistence.GetAsync(operationId, cancellationToken);
        if (!current.Succeeded || current.Value!.State != EmployeeImportOperationState.Processing) return;
        var succeeded = finalRows.Count(x => x.Status == EmployeeImportRowStatus.Succeeded);
        var failed = finalRows.Count(x => x.Status == EmployeeImportRowStatus.Failed);
        var skipped = finalRows.Count(x => x.Status == EmployeeImportRowStatus.Skipped);
        var state = succeeded == finalRows.Count ? EmployeeImportOperationState.Completed
            : succeeded > 0 ? EmployeeImportOperationState.PartiallyCompleted : EmployeeImportOperationState.Failed;
        await persistence.TransitionClaimedAsync(operationId, leaseId, state, "Import processing finished.", cancellationToken);
    }

    private bool CanRequestMode(EmployeeImportMode mode) => mode switch
    {
        EmployeeImportMode.Upsert => update?.CanRequestUpsert == true,
        EmployeeImportMode.UpdateOnly => update?.CanRequestUpdate == true,
        EmployeeImportMode.CreateOnly => authorization?.HasAnyPermission(Permissions.Employee.Create) ?? true,
        _ => false
    };

    private async Task<Result<EmployeeBulkUploadValidationResult>> ValidateAsync(byte[] bytes, EmployeeImportMode mode, CancellationToken cancellationToken,
        IReadOnlyDictionary<int, Guid>? upsertTargets = null)
    {
        await using var stream = new MemoryStream(bytes, writable: false);
        return upsertTargets is null
            ? await validation.ValidateForExecutionAsync(stream, mode, cancellationToken)
            : await validation.RevalidateUpsertAsync(stream, upsertTargets, cancellationToken);
    }

    private async Task MarkPreExecutionFailureAsync(Guid operationId, EmployeeBulkUploadValidationResult? validationResult, CancellationToken ct)
    {
        var status = await persistence.GetAsync(operationId, ct);
        if (!status.Succeeded) return;
        if (status.Value!.State == EmployeeImportOperationState.Claimed)
            await persistence.TransitionAsync(operationId, EmployeeImportOperationState.Processing, cancellationToken: ct);
        var pending = await db.EmployeeImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operationId &&
                        (x.Status == EmployeeImportRowStatus.Pending || x.Status == EmployeeImportRowStatus.Processing))
            .OrderBy(x => x.ExcelRowNumber).Select(x => x.ExcelRowNumber).ToListAsync(ct);
        foreach (var row in pending)
        {
            var rowState = await db.EmployeeImportRows.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenant.TenantId && x.OperationId == operationId && x.ExcelRowNumber == row)
                .Select(x => x.Status).SingleAsync(ct);
            if (rowState == EmployeeImportRowStatus.Processing)
                await persistence.RecoverAbandonedRowAsync(operationId, row, ct);
            await persistence.SkipRowAsync(operationId, row, "validation.changed", "Current tenant data or workbook validation changed; no employee was created for this row.", ct);
        }
        await persistence.TransitionAsync(operationId, EmployeeImportOperationState.Failed,
            validationResult is null ? "Revalidation failed." : "Workbook is no longer valid.", ct);
    }

    private async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (!stream.CanRead) return null;
        using var memory = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (memory.Length + read > MaximumWorkbookBytes) return null;
            await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return memory.Length == 0 ? null : memory.ToArray();
    }

    private bool HasTenantUser() => tenant.TenantId is Guid tenantId && tenantId != Guid.Empty && tenant.UserId is Guid userId && userId != Guid.Empty;

    private async Task TryReleasePreparationLeaseAsync(Guid operationId, Guid leaseId)
    {
        try { await persistence.ReleasePreparationLeaseAsync(operationId, leaseId, CancellationToken.None); }
        catch (Exception) { }
    }

    private static bool FixedTextEquals(string left, string right) => CryptographicOperations.FixedTimeEquals(
        Encoding.ASCII.GetBytes(left.ToUpperInvariant()), Encoding.ASCII.GetBytes(right.ToUpperInvariant()));
}
