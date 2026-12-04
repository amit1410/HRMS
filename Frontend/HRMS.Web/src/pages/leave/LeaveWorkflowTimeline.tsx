import { approverLabel, type ApprovalStep } from '../../api/leaveWorkflows.ts'
import { Card } from '../../components/Card.tsx'
import { formatDateTime } from '../../lib/format.ts'

const labels: Record<ApprovalStep['status'], string> = {
  Active: 'Current step', Unresolved: 'Awaiting administrator resolution', Waiting: 'Upcoming',
  Approved: 'Approved', Rejected: 'Rejected', Ended: 'Closed',
}

export function LeaveWorkflowTimeline({ steps }: { steps?: ApprovalStep[] }) {
  if (!steps?.length) return null
  return <Card title="Approval workflow">
    <ol>{steps.map(step => <li key={step.id}>
      <strong>{approverLabel(step.approver ?? { kind: step.kind })}</strong> · {labels[step.status]}
      {step.decidedAtUtc && <> · {formatDateTime(step.decidedAtUtc)}</>}
      {step.reason && <p>{step.reason}</p>}
    </li>)}</ol>
  </Card>
}
