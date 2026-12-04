import type { LeaveApplicabilityField, LeaveApplicabilitySelections } from '../../api/leaveConfiguration.ts'
import { formatMasterLookup } from '../../api/masterData.ts'
import { useApiQuery } from '../../hooks/useApiQuery.ts'
import { applicabilityDimensions, loadApplicabilityLookups } from './applicabilityLookups.ts'

export type WorkflowGroup = { id: string; values: LeaveApplicabilitySelections; gender?: string | null }
export const newWorkflowGroup = (): WorkflowGroup => ({ id: crypto.randomUUID(), values: {} })

export function summarizeWorkflowApplicability(
  groups: Pick<WorkflowGroup, 'values' | 'gender'>[],
  label: (field: LeaveApplicabilityField, id: string) => string,
) {
  if (!groups.length || groups.some(group => !group.gender && !Object.values(group.values).some(ids => ids.length))) {
    return 'All employees'
  }
  return groups.map(group => {
    const fields = applicabilityDimensions.flatMap(({ key, label: fieldLabel }) => {
      const ids = group.values[key]
      return ids?.length ? [fieldLabel + ' ' + ids.map(id => label(key, id)).join(' or ')] : []
    })
    return [...fields, ...(group.gender ? ['Gender ' + group.gender] : [])].join(' · ')
  }).join(' OR ')
}

export function useWorkflowApplicability(groups: WorkflowGroup[], selected: boolean) {
  const lookups = useApiQuery(signal => selected ? loadApplicabilityLookups(signal) : Promise.resolve(null), [selected])

  function fieldState(group: WorkflowGroup, key: LeaveApplicabilityField, parent?: LeaveApplicabilityField) {
    const lookup = lookups.data?.[key]
    const options = lookup?.options ?? []
    const parentIds = parent ? group.values[parent] ?? [] : []
    const allowed = parentIds.length ? options.filter(option => option.parentId && parentIds.includes(option.parentId)) : options
    const ids = group.values[key] ?? []
    const incompatible = ids.filter(id => !allowed.some(option => option.id === id && option.isActive))
    // Keep incompatible values available to deselect while excluding incompatible unselected options.
    const displayed = [...allowed, ...options.filter(option => incompatible.includes(option.id) && !allowed.includes(option))]
    const label = (id: string) => {
      const option = options.find(item => item.id === id)
      return option ? formatMasterLookup(option) : id
    }
    return { lookup, displayed, ids, incompatible, label }
  }

  const blocked = selected && groups.some(group => applicabilityDimensions.some(({ key, parent }) =>
    fieldState(group, key, parent).incompatible.length > 0))
  const summary = summarizeWorkflowApplicability(selected ? groups : [], (key, id) => {
    const option = lookups.data?.[key]?.options.find(item => item.id === id)
    return option ? formatMasterLookup(option) : id
  })

  return { fieldState, blocked, summary, retry: lookups.refetch }
}

