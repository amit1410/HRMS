import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { LeavePolicyEditorPage } from './LeavePolicyEditorPage.tsx'
import { Permissions } from '../../auth/permissions.ts'
import { makeUser, paged } from '../../test/fixtures.ts'
import { fail, installStubAdapter, ok, type StubAdapter } from '../../test/stubAdapter.ts'
import { renderAsUser } from '../../test/renderWith.tsx'

const policy = { id: 'policy-1', code: 'IND-CORP', name: 'India Corporate', description: 'Corporate leave policy', isActive: true, versionCount: 2, currentVersionNumber: 2, createdDate: '2027-01-01T00:00:00Z', modifiedDate: null, concurrencyToken: 'policy-token' }
const draft = { id: 'version-1', versionNumber: 1, effectiveFrom: '2027-01-01', effectiveTo: null, status: 'Draft' as const, priority: 10, leaveTypeCount: 0, applicabilityGroupCount: 0, createdDate: '2027-01-01T00:00:00Z', createdBy: 'admin', modifiedDate: null, concurrencyToken: 'version-token', allowedActions: { canEdit: true, canValidate: true, canPublish: true, canRetire: false, canCreateVersion: true } }
const published = { ...draft, id: 'version-2', versionNumber: 2, status: 'Published' as const, concurrencyToken: 'published-token' }
const leaveType = { id: 'leave-type-1', code: 'CL', name: 'Casual Leave', isActive: true }

describe('LeavePolicyEditorPage', () => {
  let stub: StubAdapter
  beforeEach(() => { stub = installStubAdapter() })
  afterEach(() => stub.restore())
  function renderPage(permissions: string[] = [Permissions.leave.policyView], route = '/leave-management/policies/policy-1') { return renderAsUser(<Routes><Route path="/leave-management/policies/:policyId" element={<LeavePolicyEditorPage />} /></Routes>, { user: makeUser({ permissions }), route }) }
  function setup() { stub.on('get', '/api/leave-policies/policy-1/versions', () => ({ data: ok(paged([published, draft])) })); stub.on('get', '/api/leave-policies/policy-1/editor', call => { const requestedVersionId = typeof call.params.versionId === 'string' ? call.params.versionId : undefined; const currentVersion = requestedVersionId === 'version-1' ? draft : requestedVersionId === 'version-2' ? published : null; return { data: ok({ policy, currentVersion, leaveTypes: [], applicabilityGroups: [], supportsMultiSelectApplicability: true }) } }) }
  async function selectVersion(versionId: string) { const initialSelector = await screen.findByRole('combobox', { name: 'Policy version' }); await waitFor(() => expect(initialSelector.querySelector(`option[value="${versionId}"]`)).not.toBeNull()); await userEvent.selectOptions(initialSelector, versionId); await waitFor(() => expect(screen.getByRole('combobox', { name: 'Policy version' })).toHaveValue(versionId)); await waitFor(() => expect(screen.queryByText('Loading Leave Policy')).not.toBeInTheDocument()); await waitFor(() => expect(screen.queryByText('No version selected. Create a Draft Version to begin.')).not.toBeInTheDocument()) }

  it('loads policy details and version selector', async () => { setup(); renderPage(); expect(await screen.findByRole('heading', { name: /IND-CORP/ })).toBeInTheDocument(); const selector = await screen.findByRole('combobox', { name: 'Policy version' }); expect(selector).toHaveValue(''); await waitFor(() => { expect(selector.querySelector('option[value="version-1"]')).toBeInTheDocument(); expect(selector.querySelector('option[value="version-2"]')).toBeInTheDocument() }); await selectVersion('version-1'); await waitFor(() => expect(stub.callsTo('get', '/api/leave-policies/policy-1/editor').some(call => call.params.versionId === 'version-1')).toBe(true)); expect(screen.getByText('You can view this Draft but do not have edit permission.')).toBeInTheDocument() })
  it('allows PolicyView users to inspect but not edit Draft settings', async () => { setup(); renderPage(); await selectVersion('version-1'); expect(screen.getByText('You can view this Draft but do not have edit permission.')).toBeInTheDocument(); expect(screen.queryByRole('button', { name: 'Save Draft' })).not.toBeInTheDocument(); expect(screen.queryByRole('button', { name: '+ Create Draft Version' })).not.toBeInTheDocument() })
  it('shows Published settings as read-only', async () => { setup(); renderPage([Permissions.leave.policyView], '/leave-management/policies/policy-1?versionId=version-2'); expect(await screen.findByText('This version is Published and cannot be edited.')).toBeInTheDocument(); expect(screen.queryByRole('button', { name: 'Save Draft' })).not.toBeInTheDocument() })
  it('shows Retired settings as read-only', async () => { const retired = { ...draft, status: 'Retired' as const }; stub.on('get', '/api/leave-policies/policy-1/versions', () => ({ data: ok(paged([retired])) })); stub.on('get', '/api/leave-policies/policy-1/editor', () => ({ data: ok({ policy, currentVersion: retired, leaveTypes: [], applicabilityGroups: [] }) })); renderPage([], '/leave-management/policies/policy-1?versionId=version-1'); expect(await screen.findByText('This version is Retired and retained for history.')).toBeInTheDocument() })
  it('creates a blank Draft and selects the server-generated version', async () => { setup(); const created = { ...draft, id: 'version-3', versionNumber: 3 }; stub.on('post', '/api/leave-policies/policy-1/versions', call => ({ data: ok({ ...created, effectiveFrom: typeof call.body === 'object' && call.body && 'effectiveFrom' in call.body ? String(call.body.effectiveFrom) : created.effectiveFrom }) })); renderPage([Permissions.leave.policyManage]); await selectVersion('version-1'); await userEvent.click(screen.getByRole('button', { name: '+ Create Draft Version' })); await waitFor(() => expect(stub.callsTo('post', '/api/leave-policies/policy-1/versions')[0]?.body).toMatchObject({ priority: 0, copyFromVersionId: null })); expect(await screen.findByText('Draft version 3 created.')).toBeInTheDocument() })
  it('edits and saves Draft dates and priority with its token', async () => { setup(); stub.on('put', '/api/leave-policies/policy-1/versions/version-1', () => ({ data: ok({ ...draft, priority: 12 }) })); renderPage([Permissions.leave.policyManage], '/leave-management/policies/policy-1?versionId=version-1'); await screen.findByLabelText(/^Priority/); await userEvent.clear(screen.getByLabelText(/Effective From/)); await userEvent.type(screen.getByLabelText(/Effective From/), '2027-02-01'); await userEvent.clear(screen.getByLabelText(/^Priority/)); await userEvent.type(screen.getByLabelText(/^Priority/), '12'); await userEvent.click(screen.getByRole('button', { name: 'Save Draft' })); await waitFor(() => expect(stub.callsTo('put', '/api/leave-policies/policy-1/versions/version-1')[0]?.body).toMatchObject({ effectiveFrom: '2027-02-01', priority: 12, concurrencyToken: 'version-token' })) })
  it('refreshes the editor after Leave Type save so canonical selections and version state are reloaded', async () => {
    let editorLoads = 0
    stub.on('get', '/api/leave-policies/policy-1/versions', () => ({ data: ok(paged([draft])) }))
    stub.on('get', '/api/leave-policies/policy-1/editor', () => ({ data: ok({ policy, currentVersion: draft, leaveTypes: editorLoads++ === 0 ? [] : [leaveType], applicabilityGroups: [] }) }))
    stub.on('get', '/api/leave-types', () => ({ data: ok(paged([leaveType])) }))
    stub.on('get', '/api/leave-policies/policy-1/versions/version-1/applicability', () => ({ data: ok([]) }))
    stub.on('put', '/api/leave-policies/policy-1/versions/version-1/leave-types', () => ({ data: ok([leaveType]) }))
    renderPage([Permissions.leave.policyManage], '/leave-management/policies/policy-1?versionId=version-1')
    await screen.findByText('Leave Types & Applicability')
    await userEvent.click(screen.getByText('Leave Types & Applicability'))
    const checkbox = await screen.findByRole('checkbox', { name: /CL.*Casual Leave/ })
    await userEvent.click(checkbox)
    await userEvent.click(screen.getByRole('button', { name: 'Save Leave Types' }))
    await waitFor(() => expect(editorLoads).toBe(2))
    expect(screen.getByRole('checkbox', { name: /CL.*Casual Leave/ })).toBeChecked()
  })
  it('keeps Applicability selections through Continue and Back and reloads the saved draft', async () => {
    setup()
    const route = '/leave-management/policies/policy-1?versionId=version-1'
    const applicability = '/api/leave-policies/policy-1/versions/version-1/applicability'
    const holding = { id: 'holding-1', code: 'HC1', name: 'Holding Company One', isActive: true }
    let savedGroups: unknown[] = []
    stub.on('get', '/api/leave-types', () => ({ data: ok(paged([])) }))
    stub.on('get', '/api/master-data/holding-companies', () => ({ data: ok([holding]) }))
    stub.on('get', /\/api\/master-data\//, () => ({ data: ok([]) }))
    stub.on('get', '/api/countries', () => ({ data: ok(paged([])) }))
    stub.on('get', '/api/designations', () => ({ data: ok(paged([])) }))
    stub.on('get', '/api/leave-policies/policy-1/versions/version-1/eligibility', () => ({ data: ok(null) }))
    stub.on('get', applicability, () => ({ data: ok(savedGroups) }))
    stub.on('put', applicability, call => {
      const { groups } = call.body as { groups: object[] }
      savedGroups = groups.map(group => ({ id: 'group-1', ...group }))
      return { data: ok(savedGroups) }
    })
    const page = renderPage([Permissions.leave.policyManage], route)
    await userEvent.click(await screen.findByText('Leave Types & Applicability'))
    await screen.findByText('Tenant-wide applicability')
    await userEvent.click(screen.getByRole('button', { name: /Add Applicability Group/ }))
    await userEvent.click(screen.getByRole('button', { name: 'Show Holding Company options' }))
    await userEvent.click(await screen.findByRole('checkbox', { name: 'HC1 - Holding Company One' }))
    await userEvent.click(screen.getByRole('button', { name: 'Continue' }))
    expect(screen.queryByRole('heading', { name: '4. Applicability' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Back' }))
    expect(screen.getByRole('combobox', { name: 'Holding Company' })).toHaveValue('HC1 - Holding Company One')
    expect(stub.callsTo('put', applicability)).toHaveLength(0)

    await userEvent.click(screen.getByRole('button', { name: 'Save Applicability' }))
    await screen.findByText('Applicability saved.')
    expect(stub.callsTo('put', applicability)[0]?.body).toMatchObject({ groups: [{ selectedValues: { holdingCompanyId: [holding.id] } }], concurrencyToken: draft.concurrencyToken })
    page.unmount()
    renderPage([Permissions.leave.policyManage], route)
    await userEvent.click(await screen.findByText('Leave Types & Applicability'))
    expect(await screen.findByDisplayValue('HC1 - Holding Company One')).toBeInTheDocument()
  })
  it('blocks applicability saves against a server without multi-select support', async () => {
    setup()
    stub.on('get', '/api/leave-policies/policy-1/editor', () => ({ data: ok({ policy, currentVersion: draft, leaveTypes: [], applicabilityGroups: [] }) }))
    stub.on('get', '/api/leave-types', () => ({ data: ok(paged([])) }))
    const applicability = '/api/leave-policies/policy-1/versions/version-1/applicability'
    stub.on('get', applicability, () => ({ data: ok([]) }))
    renderPage([Permissions.leave.policyManage], '/leave-management/policies/policy-1?versionId=version-1')
    await userEvent.click(await screen.findByText('Leave Types & Applicability'))
    await screen.findByText('Tenant-wide applicability')
    expect(screen.getByRole('button', { name: 'Save Applicability' })).toBeDisabled()
    expect(stub.callsTo('put', applicability)).toHaveLength(0)
  })
  it('rejects an invalid effective range without submitting', async () => { setup(); renderPage([Permissions.leave.policyManage]); await selectVersion('version-1'); await userEvent.clear(screen.getByLabelText(/Effective To/)); await userEvent.type(screen.getByLabelText(/Effective To/), '2026-12-31'); await userEvent.click(screen.getByRole('button', { name: 'Save Draft' })); expect(await screen.findByText('Effective From must be on or before Effective To.')).toBeInTheDocument(); expect(stub.callsTo('put', '/api/leave-policies/policy-1/versions/version-1')).toHaveLength(0) })
  it('preserves Draft form on a 409 conflict', async () => { setup(); stub.on('put', '/api/leave-policies/policy-1/versions/version-1', () => ({ status: 409, data: fail('Configuration changed by another user. Reload before saving.') })); renderPage([Permissions.leave.policyManage]); await selectVersion('version-1'); await userEvent.click(screen.getByRole('button', { name: 'Save Draft' })); expect(await screen.findByText(/changed by another user/)).toBeInTheDocument(); expect(screen.getByDisplayValue('2027-01-01')).toBeInTheDocument() })
  it('switches versions without mutating configuration', async () => { setup(); renderPage([Permissions.leave.policyView]); await selectVersion('version-1'); await selectVersion('version-2'); expect(await screen.findByText('This version is Published and cannot be edited.')).toBeInTheDocument(); expect(stub.callsTo('put', '/api/leave-policies/policy-1/versions/version-1')).toHaveLength(0) })
  it('presents a guided wizard and allows navigation to the review step', async () => { setup(); renderPage([Permissions.leave.policyView], '/leave-management/policies/policy-1?versionId=version-1'); expect(await screen.findByRole('navigation', { name: 'Leave Policy setup steps' })).toBeInTheDocument(); expect(screen.getByText('Overview')).toBeInTheDocument(); await userEvent.click(screen.getByText('Review & Publish')); expect(await screen.findByRole('heading', { name: '9. Review & Publish' })).toBeInTheDocument(); expect(screen.getByText('All Employees')).toBeInTheDocument() })
})
