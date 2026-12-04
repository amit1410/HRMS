import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { Permissions } from '../../auth/permissions.ts'
import { makeUser } from '../../test/fixtures.ts'
import { renderAsUser } from '../../test/renderWith.tsx'
import { installStubAdapter, ok, type StubAdapter } from '../../test/stubAdapter.ts'
import { LeaveWorkflowSettingsPage } from './LeaveWorkflowSettingsPage.tsx'

describe('leave workflow configuration', () => {
  let stub: StubAdapter
  beforeEach(() => { stub = installStubAdapter() })
  afterEach(() => stub.restore())

  function stubDraftActions() {
    stub.on('put', '/api/leave-approval-workflows/drafts', ({ body }) => ({ data: ok({
      id: 'draft', revision: 'revision', configuration: (body as { configuration: unknown }).configuration,
    }) }))
    stub.on('post', '/api/leave-approval-workflows/drafts/draft/review', () => ({ data: ok({}) }))
  }

  it('opens master lists on click and requires conflicting child selections to be reviewed', async () => {
    stub.on('get', '/api/leave-approval-workflows/settings', () => ({ data: ok({
      versions: [], assignments: [], drafts: [], managerLevels: [1, 2, 3, 4, 5], roles: [],
      policies: [{ id: 'policy', name: 'Standard', code: 'STD' }],
      leaveTypes: [{ id: 'annual', name: 'Annual leave', code: 'AN' }],
    }) }))
    stub.on('get', '/api/leave-approval-workflows/issues', () => ({ data: ok([]) }))
    stubDraftActions()
    stub.on('get', '/api/master-data/holding-companies', () => ({ data: ok([
      { id: 'a', code: 'A', name: 'Alpha', isActive: true },
      { id: 'b', code: 'B', name: 'Bravo', isActive: true },
    ]) }))
    stub.on('get', '/api/master-data/lines-of-business', () => ({ data: ok([
      { id: 'a1', code: 'A1', name: 'Accounting', parentId: 'a', isActive: true },
      { id: 'b1', code: 'B1', name: 'Benefits', parentId: 'b', isActive: true },
    ]) }))
    renderAsUser(<LeaveWorkflowSettingsPage />, { user: makeUser({
      permissions: [Permissions.leave.policyView, Permissions.leave.policyManage, Permissions.leave.policyPublish],
    }) })
    const controls = userEvent.setup()
    await controls.click(await screen.findByRole('button', { name: 'Create workflow' }))
    await controls.type(await screen.findByLabelText('Workflow name'), 'Regional approvals')
    await controls.selectOptions(screen.getByLabelText('Leave policy'), 'policy')
    expect(screen.getByLabelText('Employees')).toHaveDisplayValue('All employees')
    expect(screen.queryByRole('combobox', { name: 'LOB' })).toBeNull()
    await controls.selectOptions(screen.getByLabelText('Employees'), 'selected')
    const holding = screen.getByRole('combobox', { name: 'Holding Company' })
    const lob = screen.getByRole('combobox', { name: 'LOB' })
    await controls.click(lob)
    expect(screen.getByRole('checkbox', { name: 'Select all' })).toBeChecked()
    await controls.click(await screen.findByRole('checkbox', { name: /Benefits/ }))
    await controls.click(holding)
    await controls.click(await screen.findByRole('checkbox', { name: /Alpha/ }))
    expect(screen.getByRole('button', { name: 'Review workflow' })).toBeDisabled()
    expect(screen.getByText(/Review incompatible selections/)).toHaveTextContent('Benefits')
    await controls.click(screen.getByRole('checkbox', { name: /Bravo/ }))
    await controls.click(lob)
    expect(screen.getByRole('checkbox', { name: /Accounting/ })).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: /Benefits/ })).toBeChecked()
    await controls.type(lob, 'Accounting')
    expect(screen.queryByRole('checkbox', { name: /Benefits/ })).toBeNull()
    await controls.click(screen.getByRole('checkbox', { name: /Accounting/ }))
    expect(screen.getByRole('button', { name: 'Review workflow' })).toBeEnabled()

    await controls.selectOptions(screen.getByLabelText('Target'), 'LeaveType')
    await controls.selectOptions(screen.getByLabelText('Leave type'), 'annual')
    expect(within(screen.getByRole('region', { name: 'Applies to' })).getByRole('combobox', { name: 'LOB' }))
      .toHaveDisplayValue(/Accounting.*Benefits|Benefits.*Accounting/)
    await controls.click(screen.getByRole('button', { name: 'Review workflow' }))
    expect(await screen.findByRole('button', { name: 'Publish and assign' })).toBeInTheDocument()
    expect(stub.calls.find(call => call.url === '/api/leave-approval-workflows/drafts')?.body).toMatchObject({
      configuration: { target: 'LeaveType', targetId: 'annual', groups: [{ selectedValues: { holdingCompanyId: ['a', 'b'], lobId: ['b1', 'a1'] } }] },
    })
  })

  it('edits reporting levels and dynamic roles with named or pooled selection', async () => {
    stub.on('get', '/api/leave-approval-workflows/settings', () => ({ data: ok({
      versions: [], assignments: [], drafts: [], policies: [{ id: 'policy', name: 'Casual Leave', code: 'CL' }], leaveTypes: [], managerLevels: [1, 2, 3, 4, 5],
      roles: [
        { id: 11, name: 'Time Manager', namedApprovers: [{ userId: 'time-id', name: 'Time reviewer' }] },
        { id: 275, name: 'Leave Duty Reviewer', namedApprovers: [] },
      ],
    }) }))
    stub.on('get', '/api/leave-approval-workflows/issues', () => ({ data: ok([]) }))
    stubDraftActions()
    stub.on('post', '/api/leave-approval-workflows/drafts/draft/publish', () => ({ data: ok({
      id: 'flex', code: 'FLEX', name: 'Flexible', version: 1, steps: [],
    }) }))
    renderAsUser(<LeaveWorkflowSettingsPage />, { user: makeUser({
      permissions: [Permissions.leave.policyView, Permissions.leave.policyPublish, Permissions.leave.policyManage],
    }) })
    const controls = userEvent.setup()
    await controls.click(await screen.findByRole('button', { name: 'Create workflow' }))
    await controls.selectOptions(await screen.findByLabelText('Leave policy'), 'policy')
    await controls.type(screen.getByLabelText('Workflow name'), 'Flexible')
    expect(within(screen.getByLabelText('Manager level')).getAllByRole('option').map(option => option.textContent))
      .toEqual(['L1', 'L2', 'L3', 'L4', 'L5'])
    await controls.selectOptions(screen.getByLabelText('Manager level'), '5')
    await controls.click(screen.getByRole('button', { name: 'Add step' }))
    const time = screen.getByRole('group', { name: 'Step 2' })
    await controls.selectOptions(within(time).getByLabelText('Approver source'), 'TenantRole')
    await controls.selectOptions(within(time).getByLabelText('Tenant role'), '11')
    await controls.selectOptions(within(time).getByLabelText('Approver selection'), 'NamedApprover')
    await controls.selectOptions(within(time).getByLabelText('Named approver'), 'time-id')
    await controls.click(screen.getByRole('button', { name: 'Add step' }))
    const custom = screen.getByRole('group', { name: 'Step 3' })
    await controls.selectOptions(within(custom).getByLabelText('Approver source'), 'TenantRole')
    await controls.selectOptions(within(custom).getByLabelText('Tenant role'), '275')
    expect(screen.getByText('Casual Leave · All employees · L5 → Time Manager → Leave Duty Reviewer')).toBeInTheDocument()
    await controls.click(screen.getByRole('button', { name: 'Review workflow' }))
    await controls.click(await screen.findByRole('button', { name: 'Publish and assign' }))
    expect(await screen.findByText(/Flexible version 1 published/)).toBeInTheDocument()
    const body = stub.calls.find(call => call.url === '/api/leave-approval-workflows/drafts')?.body
    expect(body).toMatchObject({ configuration: { targetId: 'policy', groups: [], workflow: { approverSteps: [
      { kind: 'ReportingManagerLevel', managerLevel: 5 },
      { kind: 'TenantRole', roleId: 11, roleName: 'Time Manager', mode: 'NamedApprover', namedUserId: 'time-id' },
      { kind: 'TenantRole', roleId: 275, roleName: 'Leave Duty Reviewer', mode: 'AnyEligible' },
    ] } } })
  })

  it('groups saved versions into one row and starts an editable draft from the active version', async () => {
    stub.on('get', '/api/leave-approval-workflows/settings', () => ({ data: ok({
      versions: [
        { id: 'fin-v1', code: 'FIN', name: 'Finance Leave Approval', version: 1, steps: ['L1Manager'] },
        { id: 'fin-v2', code: 'FIN', name: 'Finance Leave Approval', version: 2, steps: ['L2Manager'] },
      ],
      drafts: [{ id: 'ops-draft', revision: 'old-revision', configuration: {
        workflow: { code: 'OPS', name: 'Operations Leave Approval', approverSteps: [] },
        target: 'LeaveType', targetId: 'annual', groups: [],
      } }],
      assignments: [{ id: 'assignment', target: 'LeaveType', targetId: 'annual', versionId: 'fin-v1', priority: 2 }],
      policies: [], leaveTypes: [{ id: 'annual', name: 'Annual leave', code: 'AN' }], managerLevels: [1, 2, 3, 4, 5],
    }) }))
    stub.on('get', '/api/leave-approval-workflows/issues', () => ({ data: ok([]) }))
    stubDraftActions()
    renderAsUser(<LeaveWorkflowSettingsPage />, { user: makeUser({
      permissions: [Permissions.leave.policyView, Permissions.leave.policyManage, Permissions.leave.policyPublish],
    }) })
    const controls = userEvent.setup()
    expect(await screen.findByRole('heading', { name: 'Saved workflows' })).toBeInTheDocument()
    expect(screen.getAllByRole('row')).toHaveLength(3)
    expect(screen.getByRole('row', { name: /Operations Leave Approval/ })).toHaveTextContent('Draft')
    expect(screen.getByRole('row', { name: /Finance Leave Approval/ })).toHaveTextContent('Published')
    await controls.click(screen.getByRole('button', { name: 'Edit Finance Leave Approval' }))
    expect(screen.getByLabelText('Workflow name')).toHaveValue('Finance Leave Approval')
    expect(screen.getByLabelText('Leave type')).toHaveValue('annual')
    expect(screen.getByLabelText('Manager level')).toHaveValue('1')
    await controls.click(screen.getByRole('button', { name: 'Save draft' }))
    expect(await screen.findByText('Draft saved.')).toBeInTheDocument()
    expect(stub.calls.find(call => call.url === '/api/leave-approval-workflows/drafts')?.body).toMatchObject({
      sourceVersionId: 'fin-v1', configuration: { replaceAssignmentId: 'assignment' },
    })
  })

  it('preserves visibility with an older API and explains that draft actions need the API update', async () => {
    stub.on('get', '/api/leave-approval-workflows/settings', () => ({ data: ok({
      versions: [], policies: [], leaveTypes: [],
    }) }))
    renderAsUser(<LeaveWorkflowSettingsPage />, { user: makeUser({
      permissions: [Permissions.leave.policyView, Permissions.leave.policyManage, Permissions.leave.policyPublish],
    }) })
    await userEvent.click(await screen.findByRole('button', { name: 'Create workflow' }))
    expect(await screen.findByText(/API needs the workflow draft update/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save draft' })).toBeDisabled()
  })
})
