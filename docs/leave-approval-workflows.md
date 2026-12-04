# Leave approval workflows

Open **Configuration Center → Leave Policies → Leave Approval Workflows**. The **Saved workflows** list shows the current draft or published version for each workflow. Click **Create workflow** to open a blank editor. Enter a workflow name, choose **Leave Policy** or **Leave Type**, and select its target. Leave **Employees** set to **All employees**, or choose **Selected employees** and use the employee filters. **More filters** shows the remaining dimensions. **Select all** leaves a field unrestricted, including future master records. Within a group, an employee must match at least one selected value in each restricted field. An employee can match any group.

Use **Add step** to choose each reporting level or tenant role. Use **Move up**, **Move down**, and **Remove** to set the sequence. Click **Save draft** to keep working later, or click **Review workflow** to check the summary and conflicts, then **Publish and assign**. Use **Advanced configuration** to choose a priority when employee filters overlap. To update a workflow, open **Saved workflows** and click **Edit** on its row. The currently assigned version continues routing requests until the update is published. **Steps requiring resolution** is available below the saved list.

The assignment identifies the leave policy or leave type where the workflow can be used. Leave Policy applicability determines eligibility, and the workflow version's own filters determine which eligible employees enter its sequence. For example, a policy can cover all employees of a holding company while a workflow for that policy applies only to Grade G5 employees in Finance or HR.

The workflow matches the employee's effective employment on the leave start date. A matching policy assignment takes precedence over a matching leave-type assignment. Among matching assignments for the same target, higher priority wins. Priority defaults to zero, and overlapping filters at the same priority block publishing. When neither target has a match, submission uses single-level approval. Each request keeps the immutable version, order, and initially selected accounts captured on submission.

| Approver | Source |
| --- | --- |
| Reporting Manager Level 1 | Effective Reporting Manager in Employment History |
| Reporting Manager Levels 2–5 | Supervisor 2 through Supervisor 5 on the employee’s current Supervisor Details |
| Tenant Role | A visible Role Management role ID and a named approver or any one eligible approver |

Levels 2–5 are current assignments. Supervisor Details has no separate effective-date history for those levels, so the recorded supervisor and the approver’s current employment are checked at each decision. Levels can appear anywhere in the sequence.

Tenant roles come from Role Management. A role step requires a current assignment of the selected role and an existing `Leave.Approve` grant that covers the same employee. Scopes are OR within a dimension and AND across dimensions. For example, the built-in Time Manager role needs a separate approval grant that covers the employee. A tenant-wide administrator with `Role.Manage` can create a tenant-private role and explicitly grant it `Leave.Approve` in Role Management.

A named approver must qualify for the requesting employee. In an any-one step, the first valid decision completes the step for everyone in the recorded pool. Employees cannot approve their own leave. Administrators can auditably resolve an empty or ineligible step with a currently eligible account and explicitly confirm repeated participation. If no candidate qualifies, correct the relationship, role scope, approval grant, or account link before resolving the step.

## Access and request handling

- `Leave.PolicyView` opens the configuration screen. `Leave.PolicyPublish` publishes versions. `Leave.PolicyManage` changes assignments and resolves approval steps.
- A recorded approver can act only on the active step and while their relationship or role access still qualifies. Each decision names the step it was made against. Approving an intermediate step leaves the request pending. Rejecting requires a reason and closes the remaining steps.
- **Leave Management → Leave Approvals** shows actionable requests. Employees can follow all captured steps in their own request details. Approver notifications and reminders target the active step.
- **Leave Approvals → Super Admin actions** opens a tenant request by reference and shows the audit history. The effective tenant `SuperAdmin` role authorizes explicit actions. A Super Admin who is the active approver can also act through the ordinary step. Explicit override decisions require a reason and end the configured sequence.
- Cancelling or amending a request uses its saved accounting and cancellation rules. Material amendments cancel and reverse the original and submit a linked replacement in one transaction. The replacement validates the new dates and leave type as a new submission, recalculates quantity and begins approval from the start. A closed period blocks the operation and uses the existing leave balance adjustment process. The audit records the actor, timestamp, reason, steps and before/after values.

## Rollout and existing requests

Review and apply the workflow schema, flexible-approver migration, and `20261204090000_AddLeaveWorkflowApplicability` for the tenant's database provider before deploying the matching API and frontend. The applicability migration adds the version's filter snapshot and assignment priority. Existing assignments use priority zero and existing versions apply to all employees.

The downgrade guards reject removal of the schema once a tenant publishes workflow applicability or adds assignments that the legacy target index cannot represent. Plan a restore from a verified backup for that rollback scenario.

For the normal WEB4 instance, use MigrationHost's `leave-workflow-applicability-web4` tenant-only plan after verifying a tenant backup through an isolated restore. The plan accepts only `20261204090000_AddLeaveWorkflowApplicability` and the existing WEB4 route in `hrms_catalog_anevra01_recovery`. It reads the recovery catalog to confirm tenant identity and migrates `hrms_managed_web4`. Restart port 5080 through `tools/Start-AnevraLocalQaApi.ps1 -Runtime` with the matching Release build.

For a phased rollout on a shared API, list unmigrated shard keys in `Database:LegacyRoleSchemaShardKeys`. Those shards continue to read the existing built-in role catalog and single-level approvals. Remove each key after applying the workflow migrations to that shard.

Existing pending requests have no captured steps and finish through their existing single-level approval. New requests also use single-level approval until a workflow is assigned. To introduce the feature, publish a version, configure the required employee relationships and tenant roles, assign the version and verify a new request. An administrator can deliberately amend a pending request if a material correction is needed and should proceed through the newly assigned workflow.
