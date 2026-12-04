import type { LeaveApplicabilityField } from '../../api/leaveConfiguration.ts'
import { ApplicabilityMultiSelect } from './ApplicabilityMultiSelect.tsx'
import { applicabilityDimensions } from './applicabilityLookups.ts'
import { newWorkflowGroup, type useWorkflowApplicability, type WorkflowGroup } from './useWorkflowApplicability.ts'

const commonFields: LeaveApplicabilityField[] = ['holdingCompanyId', 'lobId', 'organisationId', 'departmentId', 'gradeId', 'employeeTypeId']

export function WorkflowApplicability({ groups, onChange, model }: {
  groups: WorkflowGroup[]
  onChange: (groups: WorkflowGroup[]) => void
  model: ReturnType<typeof useWorkflowApplicability>
}) {
  return <>
    <p className="field-help">Choose values to restrict a field. Select all includes future values. Each employee must match every restricted field in at least one group.</p>
    {groups.map((group, index) => {
      function renderFields(common: boolean) {
        return <div className="applicability-grid">{applicabilityDimensions.filter(({ key }) => commonFields.includes(key) === common)
          .map(({ key, label, parent }) => {
            const { lookup, displayed, ids, incompatible, label: optionLabel } = model.fieldState(group, key, parent)
            return <ApplicabilityMultiSelect key={key} id={group.id + '-' + key} label={label}
              selectedIds={ids} options={displayed} loading={!lookup} error={lookup?.error}
              retry={model.retry} readOnly={false} incompatible={lookup && !lookup.error ? incompatible.map(optionLabel) : []}
              needsChoice={Boolean(lookup && !lookup.error && incompatible.length)}
              onChange={values => onChange(groups.map(item => item.id === group.id
                ? { ...item, values: { ...item.values, [key]: values } } : item))} />
          })}</div>
      }

      return <fieldset className="applicability-group" key={group.id}>
        <legend>{groups.length === 1 ? 'Employee filters' : 'Group ' + (index + 1)}</legend>
        {group.gender && <p>Saved gender condition {group.gender}</p>}
        {renderFields(true)}
        <details>
          <summary>More filters</summary>
          {renderFields(false)}
        </details>
        {groups.length > 1 && <button type="button" className="button button-link"
          onClick={() => onChange(groups.filter(item => item.id !== group.id))}>Remove group {index + 1}</button>}
      </fieldset>
    })}
    <button type="button" className="button button-secondary" onClick={() => onChange([...groups, newWorkflowGroup()])}>Add applicability group</button>
  </>
}
