import { useState, type FormEvent } from 'react'
import { Link } from 'react-router-dom'
import { getAdminLeaveRequest, getWorkflowSettings, overrideLeaveRequest, type AdminLeaveRequest } from '../../api/leaveWorkflows.ts'
import { toApiError } from '../../api/errors.ts'
import { Badge } from '../../components/Badge.tsx'
import { Card } from '../../components/Card.tsx'
import { Notice } from '../../components/Notice.tsx'
import { PageHeader } from '../../components/PageHeader.tsx'
import { useApiQuery } from '../../hooks/useApiQuery.ts'
import { LeaveWorkflowTimeline } from './LeaveWorkflowTimeline.tsx'

type Action = 'approve' | 'reject' | 'cancel' | 'amend'

export function LeaveWorkflowAdminPage() {
  const [reference, setReference] = useState('')
  const [record, setRecord] = useState<AdminLeaveRequest | null>(null)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [busy, setBusy] = useState(false)

  async function open(event: FormEvent) {
    event.preventDefault()
    setError('')
    setMessage('')
    setRecord(null)
    setBusy(true)
    try {
      setRecord(await getAdminLeaveRequest(reference.trim()))
    } catch (caught) {
      setError(toApiError(caught).message)
    } finally {
      setBusy(false)
    }
  }

  return <div className="leave-admin-page">
    <PageHeader title="Super Admin Leave Actions" actions={<Link className="button button-secondary" to="/leave-management/approvals">Leave Approvals</Link>} />
    <Card title="Find a leave request"><form onSubmit={event => void open(event)}>
      <label className="field">Request reference<input className="input" required value={reference} onChange={event => setReference(event.target.value)} /></label>
      <button className="button button-primary" disabled={busy}>Open request</button>
    </form></Card>
    {error && <Notice tone="error">{error}</Notice>}
    {message && <Notice tone="success">{message}</Notice>}
    {record && <>
      <Card title="Request"><p>{record.id} · {record.startDate} to {record.endDate} · {record.requestedQuantity} day(s)</p><Badge>{record.status}</Badge></Card>
      <LeaveWorkflowTimeline steps={record.steps} />
      {(record.status === 'PendingApproval' || record.status === 'Approved') && <OverrideForm key={record.id + record.status} record={record} onSave={async (action, body) => {
        const result = await overrideLeaveRequest(record.id, action, body)
        setMessage(result.replacementRequestId ? `Replacement request ${result.replacementRequestId} was submitted for approval.` : 'Admin decision recorded.')
        setRecord(await getAdminLeaveRequest(record.id))
      }} />}
      <Card title="Workflow audit history">{record.audit.length === 0 ? <p>No workflow audit entries yet.</p> : <ol>
        {record.audit.map((entry, index) => <li key={entry.occurredAtUtc + index}>
          <strong>{entry.action}</strong> · {entry.occurredAtUtc} · Account {entry.actorUserId}
          {entry.reason && <p>{entry.reason}</p>}
          <details><summary>Before and after</summary><pre>{entry.before}</pre><pre>{entry.after}</pre></details>
        </li>)}
      </ol>}</Card>
    </>}
  </div>
}

function OverrideForm({ record, onSave }: {
  record: AdminLeaveRequest
  onSave: (action: Action, body: { reason: string; leaveTypeId?: string; startDate?: string; endDate?: string; idempotencyKey?: string }) => Promise<void>
}) {
  const [action, setAction] = useState<Action>(record.status === 'Approved' ? 'cancel' : 'approve')
  const [reason, setReason] = useState('')
  const [type, setType] = useState(record.leaveTypeId)
  const [start, setStart] = useState(record.startDate)
  const [end, setEnd] = useState(record.endDate)
  const [token] = useState(() => crypto.randomUUID())
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const settings = useApiQuery(getWorkflowSettings, [])

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (!window.confirm('Record this Super Admin action?')) return
    setSaving(true)
    setError('')
    try {
      await onSave(action, action === 'amend'
        ? { reason, leaveTypeId: type, startDate: start, endDate: end, idempotencyKey: token }
        : { reason })
    } catch (caught) {
      setError(toApiError(caught).message)
    } finally {
      setSaving(false)
    }
  }

  return <Card title="Explicit override"><form onSubmit={event => void submit(event)}>
    {error && <Notice tone="error">{error}</Notice>}
    <label className="field">Admin action<select className="input" value={action} onChange={event => setAction(event.target.value as Action)}>
      {record.status === 'PendingApproval' && <><option value="approve">Override approval</option><option value="reject">Override rejection</option></>}
      <option value="cancel">Cancel request</option><option value="amend">Amend and restart approval</option>
    </select></label>
    {action === 'amend' && <>
      <p>Amendment reverses the original request and submits a replacement. The leave policy calculates its quantity from the new leave type and dates.</p>
      <label className="field">Leave type<select className="input" value={type} onChange={event => setType(event.target.value)}>
        {settings.data?.leaveTypes.some(row => row.id === record.leaveTypeId) !== true && <option value={record.leaveTypeId}>Current leave type</option>}
        {settings.data?.leaveTypes.map(row => <option key={row.id} value={row.id}>{row.name} ({row.code})</option>)}
      </select></label>
      <label className="field">Start date<input type="date" className="input" required value={start} onChange={event => setStart(event.target.value)} /></label>
      <label className="field">End date<input type="date" className="input" required value={end} onChange={event => setEnd(event.target.value)} /></label>
    </>}
    <label className="field">Required reason<textarea className="input" required maxLength={500} value={reason} onChange={event => setReason(event.target.value)} /></label>
    <button className="button button-primary" disabled={saving}>{saving ? 'Saving…' : 'Record admin action'}</button>
  </form></Card>
}
