import { Fragment, useEffect, useMemo, useState, type RefObject } from 'react'
import {
  getApplicability,
  listLeaveTypes,
  setApplicability,
  setVersionLeaveTypes,
  type LeaveApplicabilityField,
  type LeaveApplicabilityGroup,
  type LeaveApplicabilityGroupRequest,
  type LeaveApplicabilitySelections,
  type LeavePolicyVersion,
  type LeaveTypeSelection,
} from '../../api/leaveConfiguration.ts'
import { ApiError } from '../../api/errors.ts'
import { formatMasterLookup } from '../../api/masterData.ts'
import { Notice } from '../../components/Notice.tsx'
import { Spinner } from '../../components/Spinner.tsx'
import { useApiQuery } from '../../hooks/useApiQuery.ts'
import { applicabilityDimensions, loadApplicabilityLookups } from './applicabilityLookups.ts'
import { ApplicabilityMultiSelect } from './ApplicabilityMultiSelect.tsx'

interface Group {
  id: string
  gender?: string | null
  values: LeaveApplicabilitySelections
  removed: Partial<Record<LeaveApplicabilityField, string[]>>
  needsChoice: Partial<Record<LeaveApplicabilityField, boolean>>
}
function blankGroup(): Group { return { id: crypto.randomUUID(), values: {}, removed: {}, needsChoice: {} } }

function toGroup(group: LeaveApplicabilityGroup): Group {
  const values: LeaveApplicabilitySelections = {}
  for (const { key } of applicabilityDimensions) {
    const legacy = group[key]
    const selected = group.selectedValues ? group.selectedValues[key] : legacy ? [legacy] : undefined
    if (selected?.length) values[key] = selected
  }
  return { ...blankGroup(), id: group.id, values, gender: group.gender }
}

function toRequest(group: Group): LeaveApplicabilityGroupRequest {
  const selectedValues: LeaveApplicabilitySelections = {}
  for (const { key } of applicabilityDimensions) {
    const selected = group.values[key]
    if (selected?.length) selectedValues[key] = [...selected].sort()
  }
  return { selectedValues, gender: group.gender ?? null }
}

function unrestricted(group: Group) {
  return !group.gender && !Object.values(group.values).some(values => values.length) && !Object.values(group.needsChoice).some(Boolean)
}

interface Props { policyId: string; version: LeavePolicyVersion; selectedLeaveTypes: LeaveTypeSelection[]; canManage: boolean; onNotice: (message: string) => void; onChanged?: () => void; onSaved?: () => Promise<void> | void; listBoundaryRef?: RefObject<HTMLElement | null>; supportsMultiSelect?: boolean }

export function LeavePolicyConfigurationSections({ policyId, version, selectedLeaveTypes, canManage, onNotice, onChanged, onSaved, listBoundaryRef, supportsMultiSelect = true }: Props) {
  const editable = canManage && version.status === 'Draft'
  const leaveTypesQuery = useApiQuery(signal => listLeaveTypes({ pageSize: 100 }, signal), [])
  const [leaveTypeIds, setLeaveTypeIds] = useState(() => selectedLeaveTypes.map(item => item.id))
  const [leaveTypeSearch, setLeaveTypeSearch] = useState('')
  const [savingTypes, setSavingTypes] = useState(false)
  const [typeError, setTypeError] = useState<ApiError | null>(null)
  const [groups, setGroups] = useState<Group[]>([])
  const [groupsLoaded, setGroupsLoaded] = useState(false)
  const [groupsReadFailed, setGroupsReadFailed] = useState(false)
  const [groupError, setGroupError] = useState<ApiError | null>(null)
  const [savingGroups, setSavingGroups] = useState(false)
  const hasGroups = groups.length > 0
  const lookups = useApiQuery(signal => hasGroups ? loadApplicabilityLookups(signal) : Promise.resolve(null), [hasGroups])

  useEffect(() => {
    setLeaveTypeIds(selectedLeaveTypes.map(item => item.id))
  }, [selectedLeaveTypes])
  useEffect(() => {
    const controller = new AbortController()
    setGroupsLoaded(false)
    setGroupsReadFailed(false)
    setGroupError(null)
    void getApplicability(policyId, version.id, controller.signal).then(items => {
      if (controller.signal.aborted) return
      setGroups(items.map(toGroup))
      setGroupsLoaded(true)
    }).catch(error => {
      if (controller.signal.aborted) return
      setGroupError(error instanceof ApiError ? error : new ApiError('Unable to load applicability.'))
      setGroupsReadFailed(true)
      setGroupsLoaded(true)
    })
    return () => controller.abort()
  }, [policyId, version.id])

  const availableTypes = useMemo(() => {
    const items = leaveTypesQuery.data?.items ?? []
    return items.filter(item => item.isActive || leaveTypeIds.includes(item.id)).filter(item => `${item.code} ${item.name}`.toLowerCase().includes(leaveTypeSearch.toLowerCase()))
  }, [leaveTypesQuery.data, leaveTypeIds, leaveTypeSearch])

  async function saveTypes() {
    setSavingTypes(true); setTypeError(null)
    try { const saved = await setVersionLeaveTypes(policyId, version.id, { leaveTypeIds, concurrencyToken: version.concurrencyToken }); setLeaveTypeIds(saved.map(item => item.id)); await onSaved?.(); onChanged?.(); onNotice('Leave Types saved successfully.') } catch (error) { setTypeError(error instanceof ApiError ? error : new ApiError('Unable to save Leave Types.')) } finally { setSavingTypes(false) }
  }
  function updateGroup(id: string, key: LeaveApplicabilityField, selected: string[]) {
    onChanged?.()
    setGroups(current => current.map(group => {
      if (group.id !== id) return group
      const next = { ...group, values: { ...group.values, [key]: selected }, removed: { ...group.removed }, needsChoice: { ...group.needsChoice } }
      delete next.removed[key]
      delete next.needsChoice[key]
      const changed = new Set<LeaveApplicabilityField>([key])
      for (const { key: child, parent } of applicabilityDimensions) {
        if (!parent || !changed.has(parent)) continue
        const parentIds = next.values[parent] ?? []
        const childIds = next.values[child] ?? []
        if (parentIds.length === 0 || childIds.length === 0) continue
        const lookup = lookups.data?.[child]
        if (!lookup || lookup.error) {
          next.needsChoice[child] = true
          continue
        }
        const options = new Map(lookup.options.map(option => [option.id, option]))
        const retained = childIds.filter(value => {
          const parentId = options.get(value)?.parentId
          return parentId && parentIds.includes(parentId)
        })
        if (retained.length === childIds.length) {
          delete next.needsChoice[child]
          continue
        }
        next.values[child] = retained
        next.removed[child] = [...new Set([...(next.removed[child] ?? []), ...childIds.filter(value => !retained.includes(value)).map(value => {
          const option = options.get(value)
          return option ? formatMasterLookup(option) : 'Saved selection'
        })])]
        if (retained.length === 0) next.needsChoice[child] = true
        else { delete next.needsChoice[child]; changed.add(child) }
      }
      return next
    }))
  }
  const needsChoice = groups.some(group => Object.values(group.needsChoice).some(Boolean))
  const tenantWide = groups.length === 0 || groups.some(unrestricted)
  const mixedScope = groups.some(unrestricted) && groups.some(group => !unrestricted(group))

  async function saveGroups() {
    if (!supportsMultiSelect || needsChoice || !groupsLoaded || groupsReadFailed) return
    const intended = groups.map(toRequest)
    const restricted = groups.filter(group => !unrestricted(group)).map(group => JSON.stringify(toRequest(group)))
    if (new Set(restricted).size !== restricted.length) { setGroupError(new ApiError('Duplicate applicability groups are not allowed.')); return }
    setSavingGroups(true); setGroupError(null)
    try {
      const saved = await setApplicability(policyId, version.id, { groups: intended, concurrencyToken: version.concurrencyToken })
      setGroups(saved.map(toGroup))
      await onSaved?.(); onChanged?.(); onNotice('Applicability saved.')
    } catch (error) { setGroupError(error instanceof ApiError ? error : new ApiError('Unable to save applicability.')) } finally { setSavingGroups(false) }
  }

  return <>
    <section className="policy-configuration-section" aria-labelledby="leave-types-heading">
      <div className="section-heading"><div><h3 id="leave-types-heading">3. Leave Types</h3><p>Select the Leave Types governed by this Policy version.</p></div>{editable ? <button className="button button-primary" type="button" onClick={() => void saveTypes()} disabled={savingTypes}>{savingTypes ? <Spinner size={14} label="Saving…" /> : 'Save Leave Types'}</button> : null}</div>
      {typeError ? <Notice tone="error">{typeError.message}{typeError.isConflict ? ' Reload the latest version before saving.' : ''}</Notice> : null}
      <label className="field"><span>Search Leave Types</span><input className="input" type="search" value={leaveTypeSearch} onChange={event => setLeaveTypeSearch(event.target.value)} placeholder="Search by code or name" /></label>
      {leaveTypesQuery.isLoading ? <Spinner label="Loading Leave Types" /> : <div className="leave-type-selection" role="group" aria-label="Leave Type selection">{availableTypes.map(item => <label className="leave-type-option" key={item.id}><input type="checkbox" checked={leaveTypeIds.includes(item.id)} disabled={!editable || !item.isActive} onChange={event => { onChanged?.(); setLeaveTypeIds(current => event.target.checked ? [...current, item.id] : current.filter(id => id !== item.id)) }} /><span><strong>{item.code} — {item.name}</strong><small>{item.isActive ? 'Active' : 'Inactive historical reference'}</small></span></label>)}{availableTypes.length === 0 ? <p className="muted">No active Leave Types match this search.</p> : null}</div>}
    </section>
    <section className="policy-configuration-section" aria-labelledby="applicability-heading">
      <div className="section-heading"><div><h3 id="applicability-heading">4. Applicability</h3><p>Match <strong>ANY</strong> selected value within a field and <strong>ALL</strong> restricted fields within a group. Across groups, <strong>OR</strong> applies.</p></div>{editable ? <button className="button button-secondary" type="button" disabled={!groupsLoaded || groupsReadFailed || savingGroups} onClick={() => { onChanged?.(); setGroups(current => [...current, blankGroup()]) }}>+ Add Applicability Group</button> : null}</div>
      {groupError ? <Notice tone="error">{groupError.message}{groupError.isConflict ? ' Reload the latest version before saving.' : ''}</Notice> : null}
      {editable && !supportsMultiSelect && <Notice tone="info">Saving applicability requires the updated Leave Policy API.</Notice>}
      {!groupsLoaded && <Spinner label="Loading applicability" />}
      {groupsLoaded && !groupsReadFailed && tenantWide && <div className="tenant-wide-notice" role="status">
        <strong>Tenant-wide applicability</strong>
        <span>{mixedScope ? 'An unrestricted group makes this policy apply to all employees in the tenant, because an employee only needs to match one group.'
          : 'This Policy version applies to all employees in the tenant, subject to later eligibility rules.'}</span>
      </div>}
      {groupsLoaded && !groupsReadFailed && hasGroups && <div className="applicability-groups">
        {groups.map((group, index) => <Fragment key={group.id}>
          {index > 0 && <div className="applicability-or" role="separator" aria-label="OR between applicability groups">OR</div>}
          <div className="applicability-group">
          <div className="section-heading"><div><h4>Applicability Group {index + 1}</h4><p>ALL conditions in this group must match.</p></div>{editable ? <button className="button button-link" type="button" disabled={savingGroups} onClick={() => { onChanged?.(); setGroups(current => current.filter(item => item.id !== group.id)) }} aria-label={`Remove Applicability Group ${index + 1}`}>Remove group</button> : null}</div>
          {group.gender && <p className="field-help">This group includes a saved gender condition ({group.gender}).</p>}
          <div className="applicability-grid">
            {applicabilityDimensions.map(dimension => {
              const lookup = lookups.data?.[dimension.key]
              const parentIds = dimension.parent ? group.values[dimension.parent] ?? [] : []
              const options = lookup?.options ?? []
              return <ApplicabilityMultiSelect
                key={dimension.key}
                id={`applicability-${index}-${dimension.key}`}
                label={dimension.label}
                selectedIds={group.values[dimension.key] ?? []}
                options={parentIds.length ? options.filter(option => option.parentId && parentIds.includes(option.parentId)) : options}
                onChange={ids => updateGroup(group.id, dimension.key, ids)}
                readOnly={!editable || savingGroups}
                loading={!lookup}
                error={lookup?.error}
                retry={lookups.refetch}
                removed={group.removed[dimension.key]}
                needsChoice={group.needsChoice[dimension.key]}
                boundaryRef={listBoundaryRef}
              />
            })}
          </div>
          </div>
        </Fragment>)}
      </div>}
      {editable && !groupsReadFailed && <><p className="field-help">Select all leaves a field unrestricted, including future options.</p><div className="form-actions"><button className="button button-primary" type="button" onClick={() => void saveGroups()} disabled={!supportsMultiSelect || savingGroups || !groupsLoaded || needsChoice}>{savingGroups ? <Spinner size={14} label="Saving…" /> : 'Save Applicability'}</button></div></>}
    </section>
  </>
}
