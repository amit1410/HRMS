import {
  approvalSequence, workflowApprovers, type SavedWorkflowDraft,
  type WorkflowAssignment, type WorkflowSettings, type WorkflowVersion,
} from '../../api/leaveWorkflows.ts'
import { formatMasterLookup } from '../../api/masterData.ts'
import { Card } from '../../components/Card.tsx'
import { useApiQuery } from '../../hooks/useApiQuery.ts'
import { loadApplicabilityLookups } from './applicabilityLookups.ts'
import { summarizeWorkflowApplicability } from './useWorkflowApplicability.ts'

export interface WorkflowEditorSeed {
  published?: WorkflowVersion
  assignment?: WorkflowAssignment
  draft?: SavedWorkflowDraft
}

function savedWorkflows(data: WorkflowSettings) {
  const byCode = new Map<string, WorkflowEditorSeed & { assignments: WorkflowAssignment[] }>()
  const assignmentsByVersion = new Map<string, WorkflowAssignment[]>()
  for (const assignment of data.assignments ?? []) {
    const assignments = assignmentsByVersion.get(assignment.versionId) ?? []
    assignments.push(assignment)
    assignmentsByVersion.set(assignment.versionId, assignments)
  }
  for (const version of [...data.versions].sort((left, right) => right.version - left.version)) {
    const row = byCode.get(version.code) ?? { published: version, assignments: [] }
    const assignments = assignmentsByVersion.get(version.id) ?? []
    if (!row.assignment && assignments.length) {
      row.assignment = assignments[0]
      row.published = version
    }
    row.assignments.push(...assignments)
    byCode.set(version.code, row)
  }
  for (const draft of data.drafts ?? []) {
    const code = draft.configuration.workflow.code
    const row = byCode.get(code) ?? { assignments: [] }
    row.draft = draft
    byCode.set(code, row)
  }
  return [...byCode.entries()].sort(([, left], [, right]) => workflowName(left).localeCompare(workflowName(right)))
}

function workflowName(row: WorkflowEditorSeed) {
  return row.draft?.configuration.workflow.name ?? row.published?.name ?? ''
}

export function WorkflowSavedList({ data, editable, onEdit }: {
  data: WorkflowSettings
  editable: boolean
  onEdit: (workflow: WorkflowEditorSeed) => void
}) {
  const rows = savedWorkflows(data)
  const groupsFor = (row: WorkflowEditorSeed) => row.draft?.configuration.groups ?? row.published?.groups ?? []
  const hasFilters = rows.some(([, row]) => groupsFor(row).some(group =>
    Object.values(group.selectedValues ?? {}).some(ids => ids.length)))
  const lookups = useApiQuery(signal => hasFilters ? loadApplicabilityLookups(signal) : Promise.resolve(null), [hasFilters])

  return <Card title="Saved workflows" actions={editable &&
    <button type="button" className="button button-primary" onClick={() => onEdit({})}>Create workflow</button>}>
    {rows.length === 0 ? <p>No workflows have been saved.</p> : <div className="table-wrap">
      <table className="data-table">
        <thead><tr><th>Workflow name</th><th>Status</th><th>Assignment</th><th>Applies to</th><th>Approval sequence</th>
          {editable && <th scope="col">Actions</th>}</tr></thead>
        <tbody>{rows.map(([code, row]) => {
          const draft = row.draft?.configuration
          const assignments = draft ? [draft] : row.assignments
          const targetNames = assignments.filter(item => item.targetId && item.targetId !== '00000000-0000-0000-0000-000000000000')
            .map(item => {
              const target = (item.target === 'Policy' ? data.policies : data.leaveTypes).find(value => value.id === item.targetId)
              return (item.target === 'Policy' ? 'Leave Policy' : 'Leave Type') + ' · ' + (target?.name ?? 'Unavailable target')
            })
          const groups = groupsFor(row).map(group => ({ values: group.selectedValues ?? {}, gender: group.gender }))
          const summary = summarizeWorkflowApplicability(groups, (field, id) => {
            const option = lookups.data?.[field]?.options.find(item => item.id === id)
            return option ? formatMasterLookup(option) : 'Saved selection'
          })
          const sequence = draft?.workflow.approverSteps ?? (row.published ? workflowApprovers(row.published) : [])
          return <tr key={code}>
            <th scope="row">{workflowName(row)}</th>
            <td>{draft ? 'Draft' : 'Published'}{draft && row.assignment && <div>Published v{row.published?.version} is active</div>}</td>
            <td>{targetNames.length ? targetNames.map((name, index) => <div key={index}>{name}</div>) : 'Unassigned'}</td>
            <td>{summary}</td><td>{approvalSequence(sequence) || 'No steps yet'}</td>
            {editable && <td><button type="button" className="button button-link" aria-label={'Edit ' + workflowName(row)}
              onClick={() => onEdit(row)}>Edit</button></td>}
          </tr>
        })}</tbody>
      </table>
    </div>}
  </Card>
}
