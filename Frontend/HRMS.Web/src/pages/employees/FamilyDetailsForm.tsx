import { useState, type FormEvent } from 'react'
import { createFamilyMember, deleteFamilyMember, getFamilyMembers, updateFamilyMember } from '../../api/employeeSubsections.ts'
import { toApiError, type ApiError } from '../../api/errors.ts'
import type { BloodGroup, EmployeeFamily, EmployeeFamilyRequest, Gender } from '../../api/types.ts'
import { BLOOD_GROUPS, GENDERS, TITLES } from '../../api/types.ts'
import { Card } from '../../components/Card.tsx'
import { SelectField, TextField } from '../../components/fields.tsx'
import { Notice } from '../../components/Notice.tsx'
import { Spinner } from '../../components/Spinner.tsx'
import { useApiQuery } from '../../hooks/useApiQuery.ts'

const EMPTY: EmployeeFamilyRequest = { firstName: '', lastName: '', relationship: '', salutation: null, middleName: null, gender: 'Unspecified', dateOfBirth: null, bloodGroup: 'Unspecified', nationality: null, occupation: null, isNominee: false, isDependent: false, nomineePercentage: null }
const RELATIONSHIPS = ['Spouse', 'Father', 'Mother', 'Son', 'Daughter', 'Brother', 'Sister', 'Guardian', 'Other']

function displayMeta(first?: string | null, second?: string | null): string {
  const values = [first, second].filter((value): value is string => Boolean(value && value.trim()))
  return values.length ? values.join(' · ') : '—'
}

export function FamilyDetailsForm({ employeeId, onSaved }: { employeeId: string; onSaved?: () => void | Promise<void> }) {
  const records = useApiQuery((signal) => getFamilyMembers(employeeId, signal), [employeeId])
  const [editing, setEditing] = useState<EmployeeFamily | null>(null)
  const [formOpen, setFormOpen] = useState(false)
  const [values, setValues] = useState<EmployeeFamilyRequest>(EMPTY)
  const [error, setError] = useState<ApiError | null>(null)
  const [success, setSuccess] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)

  const begin = (record?: EmployeeFamily) => {
    setEditing(record ?? null)
    setFormOpen(true)
    setValues(record ? { ...record } : EMPTY)
    setError(null)
  }
  const update = (field: keyof EmployeeFamilyRequest, value: unknown) => setValues((current) => ({ ...current, [field]: value }))

  async function submit(event: FormEvent<HTMLFormElement>): Promise<void> {
    event.preventDefault()
    if (saving) return
    setSaving(true)
    setError(null)
    try {
      if (editing) {
        await updateFamilyMember(employeeId, editing.id, values)
        setSuccess('Family member updated successfully.')
      } else {
        await createFamilyMember(employeeId, values)
        setSuccess('Family member added successfully.')
      }
      setEditing(null)
      setFormOpen(false)
      setValues(EMPTY)
      await records.refetch()
      await onSaved?.()
    } catch (cause) {
      setError(toApiError(cause))
    } finally {
      setSaving(false)
    }
  }

  async function remove(id: string): Promise<void> {
    try {
      await deleteFamilyMember(employeeId, id)
      await records.refetch()
      setSuccess('Family member removed.')
    } catch (cause) {
      setError(toApiError(cause))
    }
  }

  return (
    <Card className="form-card employee-detail-form-card employee-personal-form-card employee-family-form-card">
      <div className="employee-section-heading family-section-heading">
        <div>
          <p className="eyebrow">Employee</p>
          <h2>Family Details</h2>
          <p>Manage family members and dependent information.</p>
        </div>
        <button className="button button-primary" type="button" onClick={() => begin()}>+ Add Family Member</button>
      </div>

      {error && <Notice tone="error">{error.message}</Notice>}
      {success && <Notice tone="success">{success}</Notice>}

      {records.isLoading && !records.data ? <div className="table-loading"><Spinner label="Loading family details..." /></div> : null}
      {!records.isLoading && records.data?.length ? (
        <div className="family-grid">
          {records.data.map((record) => (
            <article className="family-card" key={record.id}>
              <div className="family-card-heading">
                <span className="change-reason-badge">{record.relationship}</span>
                <span className="family-card-state">{record.isDependent ? 'Dependent' : record.isNominee ? 'Nominee' : 'Family member'}</span>
              </div>
              <h3>{record.salutation ? `${record.salutation} ` : ''}{record.firstName} {record.middleName ? `${record.middleName} ` : ''}{record.lastName}</h3>
              <p>{displayMeta(record.gender, record.dateOfBirth)}</p>
              <p>{record.occupation || 'Occupation not provided'}</p>
              <div className="form-actions family-card-actions">
                <button className="button button-secondary" type="button" onClick={() => begin(record)}>Edit</button>
                <button className="button button-danger" type="button" onClick={() => void remove(record.id)}>Remove</button>
              </div>
            </article>
          ))}
        </div>
      ) : null}
      {!records.isLoading && records.data && records.data.length === 0 ? <Notice tone="info">No family members have been added yet.</Notice> : null}

      {formOpen && (
        <form className="family-editor" onSubmit={submit} noValidate>
          <fieldset className="form-section">
            <legend>{editing ? 'Edit Family Member' : 'Add Family Member'}</legend>
            <div className="employee-subsection-title">Personal information<span>Identity and relationship details for this family member</span></div>
            <div className="form-grid">
              <SelectField id="familySalutation" label="Title" value={values.salutation ?? ''} onChange={(value) => update('salutation', value || null)} options={[{ value: '', label: '— Select title —' }, ...TITLES.map((value) => ({ value, label: value }))]} />
              <TextField id="familyFirstName" label="First name" value={values.firstName} onChange={(value) => update('firstName', value)} required />
              <TextField id="familyMiddleName" label="Middle name" value={values.middleName ?? ''} onChange={(value) => update('middleName', value)} />
              <TextField id="familyLastName" label="Last name" value={values.lastName} onChange={(value) => update('lastName', value)} required />
              <SelectField id="familyRelationship" label="Relationship" value={values.relationship} onChange={(value) => update('relationship', value)} options={[{ value: '', label: '— Select relationship —' }, ...RELATIONSHIPS.map((value) => ({ value, label: value }))]} required />
              <SelectField id="familyGender" label="Gender" value={values.gender} onChange={(value) => update('gender', value as Gender)} options={GENDERS.map((value) => ({ value, label: value }))} />
            </div>
          </fieldset>
          <fieldset className="form-section">
            <legend>Additional information</legend>
            <div className="form-grid">
              <TextField id="familyDateOfBirth" label="Date of birth" type="date" value={values.dateOfBirth ?? ''} onChange={(value) => update('dateOfBirth', value || null)} />
              <SelectField id="familyBloodGroup" label="Blood group" value={values.bloodGroup} onChange={(value) => update('bloodGroup', value as BloodGroup)} options={BLOOD_GROUPS.map((value) => ({ value, label: value }))} />
              <TextField id="familyOccupation" label="Occupation" value={values.occupation ?? ''} onChange={(value) => update('occupation', value)} />
              <label className="check-row"><input type="checkbox" checked={values.isDependent} onChange={(event) => update('isDependent', event.target.checked)} /> Is Dependent</label>
              <label className="check-row"><input type="checkbox" checked={values.isNominee} onChange={(event) => update('isNominee', event.target.checked)} /> Is Nominee</label>
              {values.isNominee && <TextField id="familyNomineePercentage" label="Nominee percentage" type="number" min="0.01" max="100" value={values.nomineePercentage?.toString() ?? ''} onChange={(value) => update('nomineePercentage', value ? Number(value) : null)} required />}
            </div>
          </fieldset>
          <div className="form-actions employee-form-actions">
            <button className="button button-secondary" type="button" onClick={() => { setEditing(null); setFormOpen(false) }}>Cancel</button>
            <button className="button button-primary" type="submit" disabled={saving}>{saving ? <Spinner size={14} label="Saving..." /> : 'Save Family Member'}</button>
          </div>
        </form>
      )}
    </Card>
  )
}
