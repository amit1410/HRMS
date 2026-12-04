import { useState, type FormEvent } from 'react'
import {
  approvalSequence, approverLabel, assignWorkflow, getWorkflowSettings, listWorkflowIssues, publishSavedWorkflow, reviewSavedWorkflow, saveWorkflowDraft, workflowApprovers,
  resolveWorkflowIssue, type AssignedWorkflowDraft, type WorkflowApprover, type WorkflowIssue, type WorkflowSettings, type WorkflowTarget,
} from '../../api/leaveWorkflows.ts'
import { toApiError } from '../../api/errors.ts'
import { useAuth } from '../../auth/useAuth.ts'
import { Permissions } from '../../auth/permissions.ts'
import { Card } from '../../components/Card.tsx'
import { Notice } from '../../components/Notice.tsx'
import { PageHeader } from '../../components/PageHeader.tsx'
import { Spinner } from '../../components/Spinner.tsx'
import { useApiQuery } from '../../hooks/useApiQuery.ts'
import { WorkflowApplicability } from './WorkflowApplicability.tsx'
import { newWorkflowGroup, useWorkflowApplicability } from './useWorkflowApplicability.ts'
import { WorkflowSavedList, type WorkflowEditorSeed } from './WorkflowSavedList.tsx'

export function LeaveWorkflowSettingsPage() {
  const { can } = useAuth()
  const settings = useApiQuery(getWorkflowSettings, [])
  const [editor, setEditor] = useState<WorkflowEditorSeed>()
  const [notice, setNotice] = useState('')
  const canManage = can(Permissions.leave.policyManage)

  return <div className="leave-admin-page">
    <PageHeader title="Leave Approval Workflows" />
    {settings.isLoading && <Spinner label="Loading leave approval workflows" />}
    {settings.error && <Notice tone="error">{settings.error.message}</Notice>}
    {notice && <Notice tone="success">{notice}</Notice>}
    {settings.data && (editor ? <WorkflowEditor data={settings.data} seed={editor} canPublish={can(Permissions.leave.policyPublish)}
      onBack={() => setEditor(undefined)} onPublish={message => {
        setNotice(message)
        setEditor(undefined)
        settings.refetch()
      }} onSave={settings.refetch} /> : <>
      <WorkflowSavedList data={settings.data} editable={canManage} onEdit={seed => { setNotice(''); setEditor(seed) }} />
      <details><summary>Published versions and assignments</summary>
        <WorkflowAssignments data={settings.data} canManage={canManage} refresh={settings.refetch} />
      </details>
      {canManage && <details><summary>Steps requiring resolution</summary><UnresolvedApprovals /></details>}
    </>)}
  </div>
}

type DraftStep = WorkflowApprover & { editorId: string }

function draftStep(approver: WorkflowApprover): DraftStep {
  return { ...approver, editorId: crypto.randomUUID() }
}

function WorkflowEditor({ data, seed, canPublish, onBack, onPublish, onSave }: {
  data: WorkflowSettings; seed: WorkflowEditorSeed; canPublish: boolean
  onBack: () => void; onPublish: (message: string) => void; onSave: () => void
}) {
  const configuration = seed.draft?.configuration
  const savedGroups = configuration?.groups ?? seed.published?.groups ?? []
  const [savedDraft, setSavedDraft] = useState(seed.draft)
  const [code] = useState(() => configuration?.workflow.code ?? seed.published?.code ?? crypto.randomUUID())
  const [target, setTarget] = useState<WorkflowTarget>(configuration?.target ?? seed.assignment?.target ?? 'Policy')
  const [targetId, setTargetId] = useState(configuration?.targetId ?? seed.assignment?.targetId ?? '')
  const [selected, setSelected] = useState(savedGroups.length > 0)
  const [groups, setGroups] = useState(() => savedGroups.length ? savedGroups.map(group => ({
    ...newWorkflowGroup(), values: group.selectedValues ?? {}, gender: group.gender,
  })) : [newWorkflowGroup()])
  const [priority, setPriority] = useState(String(configuration?.priority ?? seed.assignment?.priority ?? ''))
  const [reviewed, setReviewed] = useState('')
  const applicability = useWorkflowApplicability(groups, selected)
  const [name, setName] = useState(configuration?.workflow.name ?? seed.published?.name ?? '')
  const [steps, setSteps] = useState(() => (configuration?.workflow.approverSteps ??
    (seed.published ? workflowApprovers(seed.published) : [{ kind: 'ReportingManagerLevel', managerLevel: 1 } as const])).map(draftStep))
  const [working, setWorking] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const levels = data.managerLevels ?? []
  const roles = data.roles ?? []
  const supportsDrafts = data.drafts != null
  const canPublishDraft = steps.length > 0 && steps.every(step => {
    if (step.kind === 'ReportingManagerLevel') return levels.includes(step.managerLevel ?? 0)
    if (step.kind !== 'TenantRole') return Boolean(seed.published || seed.draft?.sourceVersionId)
    return step.kind === 'TenantRole' && roles.some(role => role.id === step.roleId &&
      (step.mode === 'AnyEligible' || role.namedApprovers.some(actor => actor.userId === step.namedUserId)))
  })

  function move(index: number, direction: number) {
    setSteps(previous => {
      const ordered = [...previous]
      const current = ordered[index]
      const next = ordered[index + direction]
      if (!current || !next) return previous
      ordered[index + direction] = current
      ordered[index] = next
      return ordered
    })
  }

  function update(editorId: string, approver: WorkflowApprover) {
    setSteps(previous => previous.map(step => step.editorId === editorId ? { ...approver, editorId } : step))
  }

  const targets = target === 'Policy' ? data.policies : data.leaveTypes
  const targetName = targets.find(row => row.id === targetId)?.name
  const draft: AssignedWorkflowDraft = {
    workflow: { code, name: name.trim(), approverSteps: steps.map(({ editorId: _editorId, ...step }) => step) },
    target, targetId: targetName ? targetId : '',
    groups: selected ? groups.map(({ values, gender }) => ({ selectedValues: values, gender })) : [],
    priority: priority === '' ? undefined : Number(priority),
    replaceAssignmentId: configuration?.replaceAssignmentId ?? seed.assignment?.id,
  }
  const fingerprint = JSON.stringify(draft)
  const isReviewed = reviewed === fingerprint
  const invalid = !targetName || !name.trim() || !canPublishDraft || applicability.blocked

  async function persistDraft() {
    const stored = await saveWorkflowDraft(draft, savedDraft?.revision, seed.published?.id)
    setSavedDraft(stored)
    onSave()
    return stored
  }

  async function saveDraft() {
    if (!name.trim() || working || !supportsDrafts) return
    setWorking(true)
    setError('')
    setReviewed('')
    try {
      await persistDraft()
      setMessage('Draft saved.')
    } catch (caught) {
      setError(toApiError(caught).message)
    } finally {
      setWorking(false)
    }
  }

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (invalid || working || !supportsDrafts || !canPublish) return
    setWorking(true)
    setError('')
    setMessage('')
    try {
      if (!isReviewed) {
        const stored = await persistDraft()
        await reviewSavedWorkflow(stored)
        setReviewed(fingerprint)
        return
      }
      if (!savedDraft) return
      const version = await publishSavedWorkflow(savedDraft)
      onPublish(version.name + ' version ' + version.version + ' published and assigned.')
    } catch (caught) {
      setReviewed('')
      setError(toApiError(caught).message)
    } finally {
      setWorking(false)
    }
  }

  return <Card title={seed.published || seed.draft ? 'Edit workflow' : 'Create workflow'}
    actions={<button type="button" className="button button-link" disabled={working} onClick={onBack}>Back to saved workflows</button>}>
    {!supportsDrafts && <Notice tone="error">The API needs the workflow draft update before you can save or publish.</Notice>}
    {seed.assignment && <p className="field-help">Published version {seed.published?.version} stays active until you publish this draft.</p>}
    <form onSubmit={event => void submit(event)}>
      {message && <Notice tone="success">{message}</Notice>}
      <div className="form-grid">
        <label className="field">Workflow name<input className="input" required maxLength={120} value={name} onChange={event => setName(event.target.value)} /></label>
        <label className="field">Target<select className="input" value={target} onChange={event => {
          setTarget(event.target.value as WorkflowTarget)
          setTargetId('')
        }}>
          <option value="Policy">Leave Policy</option>
          <option value="LeaveType">Leave Type</option>
        </select></label>
        <label className="field">{target === 'Policy' ? 'Leave policy' : 'Leave type'}<select className="input" value={targetId} required
          onChange={event => setTargetId(event.target.value)}>
          <option value="">Choose a target</option>
          {targets.map(row => <option key={row.id} value={row.id}>{row.name} ({row.code})</option>)}
        </select></label>
      </div>
      <section aria-labelledby="workflow-applies-to">
        <h3 id="workflow-applies-to">Applies to</h3>
        <p className="field-help">Choose which eligible employees follow this workflow. These filters belong to the workflow and apply to the selected leave policy or leave type.</p>
        <label className="field">Employees<select className="input" value={selected ? 'selected' : 'all'} onChange={event => setSelected(event.target.value === 'selected')}>
          <option value="all">All employees</option>
          <option value="selected">Selected employees</option>
        </select></label>
        {selected && <WorkflowApplicability groups={groups} onChange={setGroups} model={applicability} />}
        {applicability.blocked && <Notice tone="error">Review the flagged employee filters before publishing.</Notice>}
      </section>
      <h3>Approval steps</h3>
      <ol>{steps.map((step, index) => {
        const role = roles.find(item => item.id === step.roleId)
        return <li key={step.editorId}>
          <fieldset className="workflow-step">
            <legend>Step {index + 1}</legend>
            <div className="workflow-step-fields">
              <label className="field">Approver source<select className="input" value={step.kind} onChange={event => update(step.editorId,
                event.target.value === 'TenantRole' ? { kind: 'TenantRole', mode: 'AnyEligible' }
                  : { kind: 'ReportingManagerLevel', managerLevel: levels[0] })}>
                <option value="ReportingManagerLevel">Reporting Manager Level</option>
                <option value="TenantRole">Tenant Role</option>
                {step.kind !== 'ReportingManagerLevel' && step.kind !== 'TenantRole' &&
                  <option value={step.kind}>Legacy {approverLabel(step)}</option>}
              </select></label>
              {step.kind === 'ReportingManagerLevel' && <label className="field">Manager level<select className="input" value={step.managerLevel ?? ''} onChange={event =>
                update(step.editorId, { kind: 'ReportingManagerLevel', managerLevel: Number(event.target.value) })}>
                {levels.map(level => <option key={level} value={level}>L{level}</option>)}
              </select></label>}
              {step.kind === 'TenantRole' && <>
                <label className="field">Tenant role<select className="input" required value={step.roleId ?? ''} onChange={event => {
                  const selected = roles.find(item => item.id === Number(event.target.value))
                  update(step.editorId, { kind: 'TenantRole', roleId: selected?.id, roleName: selected?.name, mode: step.mode ?? 'AnyEligible' })
                }}><option value="">Choose role</option>
                  {roles.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
                </select></label>
                <label className="field">Approver selection<select className="input" value={step.mode ?? 'AnyEligible'} onChange={event =>
                  update(step.editorId, { ...step, mode: event.target.value === 'NamedApprover' ? 'NamedApprover' : 'AnyEligible', namedUserId: null })}>
                  <option value="AnyEligible">Any one eligible approver</option>
                  <option value="NamedApprover">Named eligible approver</option>
                </select></label>
                {step.mode === 'NamedApprover' && <label className="field">Named approver<select className="input" required value={step.namedUserId ?? ''} onChange={event =>
                  update(step.editorId, { ...step, namedUserId: event.target.value || null })}>
                  <option value="">Choose approver</option>{role?.namedApprovers.map(actor => <option key={actor.userId} value={actor.userId}>{actor.name}</option>)}
                </select></label>}
              </>}
          <div className="workflow-step-actions">
            <button type="button" className="button button-link" aria-label={'Move step ' + (index + 1) + ' up'} disabled={index === 0} onClick={() => move(index, -1)}>Move up</button>
            <button type="button" className="button button-link" aria-label={'Move step ' + (index + 1) + ' down'} disabled={index === steps.length - 1} onClick={() => move(index, 1)}>Move down</button>
            <button type="button" className="button button-link" aria-label={'Remove step ' + (index + 1)} onClick={() => setSteps(previous => previous.filter(item => item.editorId !== step.editorId))}>Remove</button>
          </div>
          </div>
          </fieldset>
        </li>
      })}</ol>
      <button type="button" className="button button-secondary" onClick={() => setSteps(previous =>
        [...previous, draftStep({ kind: 'ReportingManagerLevel', managerLevel: levels[0] })])}>Add step</button>
      <details>
        <summary>Advanced configuration</summary>
        <div className="form-grid">
          <label className="field">Priority<input className="input" type="number" step={1} min={-2147483648} max={2147483647}
            value={priority} onChange={event => setPriority(event.target.value)} placeholder="0" /></label>
        </div>
        <p className="field-help">Higher priority wins when workflows for the same target overlap. The default is 0.</p>
      </details>
      <h3>Review &amp; publish</h3>
      <p>{[targetName ?? 'Choose a leave policy or leave type', applicability.summary,
        approvalSequence(steps)]
        .filter(Boolean).join(' · ')}</p>
      {error && <Notice tone="error">{error}</Notice>}
      {isReviewed && <Notice tone="success">Ready to publish and assign.</Notice>}
      <div className="page-actions">
        <button type="button" className="button button-secondary" disabled={working || !name.trim() || !supportsDrafts}
          onClick={() => void saveDraft()}>Save draft</button>
        {canPublish && <button className="button button-primary" disabled={working || invalid || !supportsDrafts}>
          {isReviewed ? 'Publish and assign' : 'Review workflow'}
        </button>}
      </div>
    </form>
  </Card>
}

function WorkflowAssignments({ data, canManage, refresh }: { data: WorkflowSettings; canManage: boolean; refresh: () => void }) {
  const [policyId, setPolicyId] = useState('')
  const [typeId, setTypeId] = useState('')
  const [target, setTarget] = useState<WorkflowTarget>('Policy')
  const [versionId, setVersionId] = useState('')
  const [working, setWorking] = useState(false)
  const [error, setError] = useState('')
  const policy = data.policies.find(row => row.id === policyId)
  const leaveType = data.leaveTypes.find(row => row.id === typeId)
  const effective = data.versions.find(version => version.id === (policy?.versionId ?? leaveType?.versionId))

  async function remove(assignment: NonNullable<WorkflowSettings['assignments']>[number]) {
    setWorking(true)
    setError('')
    try {
      await assignWorkflow({ ...assignment, assignmentId: assignment.id, versionId: null })
      refresh()
    } catch (caught) {
      setError(toApiError(caught).message)
    } finally {
      setWorking(false)
    }
  }

  async function save(event: FormEvent) {
    event.preventDefault()
    setWorking(true)
    setError('')
    try {
      await assignWorkflow({ target, targetId: target === 'Policy' ? policyId : typeId, versionId: versionId || null })
      refresh()
    } catch (caught) {
      setError(toApiError(caught).message)
    } finally {
      setWorking(false)
    }
  }

  return <Card title="Workflow assignments">
    <p>The policy’s assigned version takes precedence. If the policy has no workflow, the leave type’s version applies. Requests without either assignment use single-level approval.</p>
    {error && <Notice tone="error">{error}</Notice>}
    <ul>{data.assignments?.map(assignment => {
      const version = data.versions.find(item => item.id === assignment.versionId)
      const row = (assignment.target === 'Policy' ? data.policies : data.leaveTypes).find(item => item.id === assignment.targetId)
      return <li key={assignment.id}>{row?.name} · {version?.name} v{version?.version} · Priority {assignment.priority}
        {canManage && <button type="button" className="button button-link" disabled={working} onClick={() => void remove(assignment)}>Remove assignment</button>}
      </li>
    })}</ul>
    <form onSubmit={event => void save(event)}>
      <div className="form-grid">
        <label className="field">Legacy leave policy<select className="input" value={policyId} onChange={event => setPolicyId(event.target.value)}><option value="">Select a policy</option>
          {data.policies.map(row => <option key={row.id} value={row.id}>{row.name} ({row.code})</option>)}</select></label>
        <label className="field">Legacy leave type<select className="input" value={typeId} onChange={event => setTypeId(event.target.value)}><option value="">Select a leave type</option>
          {data.leaveTypes.map(row => <option key={row.id} value={row.id}>{row.name} ({row.code})</option>)}</select></label>
      </div>
      {(policy || leaveType) && <p><strong>Legacy assignment</strong> {effective
        ? `${effective.name} v${effective.version} · ${workflowApprovers(effective).map(approverLabel).join(' → ')}`
        : 'None'}</p>}
      {canManage && <div className="form-grid">
        <label className="field">Assignment applies to<select className="input" value={target} onChange={event => setTarget(event.target.value as WorkflowTarget)}>
          <option value="Policy">Selected leave policy</option><option value="LeaveType">Selected leave type</option>
        </select></label>
        <label className="field">Published version<select className="input" value={versionId} onChange={event => setVersionId(event.target.value)}>
          <option value="">Remove assignment</option>{data.versions.map(version => <option key={version.id} value={version.id}>{version.name} v{version.version} ({version.code})</option>)}
        </select></label>
        <button className="button button-primary" disabled={working || !(target === 'Policy' ? policyId : typeId)}>Save assignment</button>
      </div>}
    </form>
  </Card>
}

function UnresolvedApprovals() {
  const issues = useApiQuery(listWorkflowIssues, [])
  return <Card>
    {issues.error && <Notice tone="error">{issues.error.message}</Notice>}
    {issues.isLoading && <Spinner label="Loading unresolved steps" />}
    {issues.data?.length === 0 && <p>There are no unresolved steps.</p>}
    {issues.data?.map(issue => <IssueForm key={issue.stepId} issue={issue} refresh={issues.refetch} />)}
  </Card>
}

function IssueForm({ issue, refresh }: { issue: WorkflowIssue; refresh: () => void }) {
  const [userId, setUserId] = useState('')
  const [reason, setReason] = useState('')
  const [allowRepeatApprover, setRepeat] = useState(false)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')

  async function resolve(event: FormEvent) {
    event.preventDefault()
    setSaving(true)
    setError('')
    try {
      await resolveWorkflowIssue(issue, { userId, reason, allowRepeatApprover })
      refresh()
    } catch (caught) {
      setError(toApiError(caught).message)
    } finally {
      setSaving(false)
    }
  }

  return <form onSubmit={event => void resolve(event)}>
    <h3>Step {issue.position} · {approverLabel(issue.approver ?? { kind: issue.kind })}</h3>
    <p>Request {issue.requestId}</p><p>{issue.issue}</p>
    {error && <Notice tone="error">{error}</Notice>}
    {issue.candidates.length === 0 ? <p>Correct the employee relationship, role scope, or account link, then reload this list.</p> : <>
      <label className="field">Eligible approver<select className="input" value={userId} onChange={event => setUserId(event.target.value)} required>
        <option value="">Choose an account</option>{issue.candidates.map(actor => <option key={actor.userId} value={actor.userId}>{actor.name}</option>)}
      </select></label>
      <label className="field">Resolution reason<input className="input" maxLength={500} value={reason} onChange={event => setReason(event.target.value)} required /></label>
      <label><input type="checkbox" checked={allowRepeatApprover} onChange={event => setRepeat(event.target.checked)} /> Allow this account to act at multiple steps</label>
      <button className="button button-primary" disabled={saving}>Resolve step</button>
    </>}
  </form>
}
