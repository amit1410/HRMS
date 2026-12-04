import { api, request } from './client.ts'
import type { LeaveApplicabilityGroupRequest } from './leaveConfiguration.ts'
import type { ApiResponse } from './types.ts'
import type { LeaveApprovalDetail, LeaveApprovalListItem, LeaveApprovalResult, LeaveRequestPage, LeaveRequestStatus } from './leaveRequests.ts'

export const approverKinds = ['L1Manager', 'L2Manager', 'HRBP', 'ERO', 'CHRO', 'SuperAdmin'] as const
export type ApproverKind = typeof approverKinds[number]
export const approverLabels: Record<ApproverKind, string> = {
  L1Manager: 'L1 Manager', L2Manager: 'L2 Manager', HRBP: 'HRBP',
  ERO: 'Employee Relationship Officer', CHRO: 'CHRO', SuperAdmin: 'Super Admin',
}
export type WorkflowTarget = 'Policy' | 'LeaveType'
export type RoleApproverMode = 'AnyEligible' | 'NamedApprover'
export type WorkflowApprover = {
  kind: ApproverKind | 'ReportingManagerLevel' | 'TenantRole'
  managerLevel?: number | null
  roleId?: number | null
  mode?: RoleApproverMode | null
  namedUserId?: string | null
  roleName?: string | null
}

export function approverLabel(approver: WorkflowApprover): string {
  if (approver.kind === 'ReportingManagerLevel') return `Manager Level ${approver.managerLevel ?? ''}`.trim()
  if (approver.kind === 'TenantRole') return approver.roleName ?? 'Tenant role'
  return approverLabels[approver.kind]
}

export function workflowApprovers(version: WorkflowVersion): WorkflowApprover[] {
  return version.approverSteps ?? version.steps.map(kind => {
    if (kind === 'L1Manager' || kind === 'L2Manager') return { kind: 'ReportingManagerLevel', managerLevel: kind === 'L1Manager' ? 1 : 2 }
    return { kind }
  })
}

export function approvalSequence(steps: WorkflowApprover[]) {
  return steps.map(step => step.kind === 'ReportingManagerLevel' ? 'L' + (step.managerLevel ?? '?') : approverLabel(step)).join(' → ')
}

export interface WorkflowRole { id: number; name: string; namedApprovers: { userId: string; name: string }[] }

export interface ApprovalStep {
  id: string
  versionId: string
  position: number
  kind: WorkflowApprover['kind']
  approver?: WorkflowApprover
  status: 'Waiting' | 'Active' | 'Unresolved' | 'Approved' | 'Rejected' | 'Ended'
  activatedAtUtc?: string
  decidedAtUtc?: string
  reason?: string
}

export interface WorkflowVersion {
  id: string
  code: string
  name: string
  version: number
  steps: ApproverKind[]
  groups?: LeaveApplicabilityGroupRequest[]
  approverSteps?: WorkflowApprover[]
}

export interface WorkflowTargetRow { id: string; code: string; name: string; versionId?: string | null }
export interface WorkflowAssignment { id: string; target: WorkflowTarget; targetId: string; versionId: string; priority: number }
export interface WorkflowSettings {
  assignments?: WorkflowAssignment[]
  drafts?: SavedWorkflowDraft[]
  versions: WorkflowVersion[]
  policies: WorkflowTargetRow[]
  leaveTypes: WorkflowTargetRow[]
  managerLevels?: number[]
  roles?: WorkflowRole[]
}
export interface WorkflowIssue {
  requestId: string
  stepId: string
  position: number
  kind: WorkflowApprover['kind']
  approver?: WorkflowApprover
  issue: string
  candidates: { userId: string; name: string }[]
}
export interface AdminLeaveRequest {
  id: string
  leaveTypeId: string
  startDate: string
  endDate: string
  requestedQuantity: number
  status: LeaveRequestStatus
  steps: ApprovalStep[]
  audit: { actorUserId: string; action: string; reason: string; before: string; after: string; occurredAtUtc: string }[]
}

const base = '/api/leave-approval-workflows'

export function getWorkflowSettings(signal?: AbortSignal) {
  return request(() => api.get<ApiResponse<WorkflowSettings>>(`${base}/settings`, { signal }))
}
export function publishWorkflow(body: { code: string; name: string; steps?: ApproverKind[]; approverSteps?: WorkflowApprover[] }) {
  return request(() => api.post<ApiResponse<WorkflowVersion>>(`${base}/versions`, body))
}
export interface AssignedWorkflowDraft {
  workflow: { code: string; name: string; approverSteps: WorkflowApprover[] }
  target: WorkflowTarget
  targetId: string
  groups: LeaveApplicabilityGroupRequest[]
  priority?: number
  replaceAssignmentId?: string
}
export interface SavedWorkflowDraft {
  id: string
  revision: string
  configuration: AssignedWorkflowDraft
  sourceVersionId?: string | null
}
export function saveWorkflowDraft(configuration: AssignedWorkflowDraft, revision?: string, sourceVersionId?: string) {
  return request(() => api.put<ApiResponse<SavedWorkflowDraft>>(base + '/drafts', {
    configuration: { ...configuration, targetId: configuration.targetId || '00000000-0000-0000-0000-000000000000' },
    revision, sourceVersionId,
  }))
}
export function reviewSavedWorkflow(draft: SavedWorkflowDraft) {
  return request(() => api.post<ApiResponse<WorkflowVersion>>(`${base}/drafts/${draft.id}/review`, { revision: draft.revision }))
}
export function publishSavedWorkflow(draft: SavedWorkflowDraft) {
  return request(() => api.post<ApiResponse<WorkflowVersion>>(`${base}/drafts/${draft.id}/publish`, { revision: draft.revision }))
}
export function reviewWorkflow(body: AssignedWorkflowDraft) {
  return request(() => api.post<ApiResponse<WorkflowVersion>>(base + '/review', body))
}
export function publishAssignedWorkflow(body: AssignedWorkflowDraft) {
  return request(() => api.post<ApiResponse<WorkflowVersion>>(base + '/publish', body))
}
export function assignWorkflow(body: { target: WorkflowTarget; targetId: string; versionId: string | null; assignmentId?: string }) {
  return request(() => api.put<ApiResponse<boolean>>(`${base}/assignments`, body))
}
export function listWorkflowIssues(signal?: AbortSignal) {
  return request(() => api.get<ApiResponse<WorkflowIssue[]>>(`${base}/issues`, { signal }))
}
export function resolveWorkflowIssue(issue: WorkflowIssue, body: { userId: string; reason: string; allowRepeatApprover: boolean }) {
  return request(() => api.put<ApiResponse<boolean>>(`${base}/${issue.requestId}/steps/${issue.stepId}/resolve`, body))
}
export function listWorkflowApprovals(page: number, pageSize: number) {
  return request(() => api.get<ApiResponse<LeaveRequestPage<LeaveApprovalListItem>>>(`${base}/inbox`, { params: { page, pageSize } }))
}
export function getWorkflowApproval(requestId: string) {
  return request(() => api.get<ApiResponse<LeaveApprovalDetail>>(`${base}/inbox/${requestId}`))
}
export function decideWorkflowStep(requestId: string, stepId: string, kind: 'approve' | 'reject', reason: string) {
  return request(() => api.post<ApiResponse<LeaveApprovalResult>>(`${base}/${requestId}/steps/${kind}`, { stepId, reason }))
}
export function getAdminLeaveRequest(requestId: string, signal?: AbortSignal) {
  return request(() => api.get<ApiResponse<AdminLeaveRequest>>(`${base}/admin/${requestId}`, { signal }))
}
export function overrideLeaveRequest(requestId: string, action: 'approve' | 'reject' | 'cancel' | 'amend', body: {
  reason: string; leaveTypeId?: string; startDate?: string; endDate?: string; idempotencyKey?: string
}) {
  return request(() => api.post<ApiResponse<{ requestId: string; status: LeaveRequestStatus; replacementRequestId?: string }>>(`${base}/admin/${requestId}/${action}`, body))
}
