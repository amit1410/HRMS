import { listCountries } from '../../api/countries.ts'
import { listDesignations } from '../../api/designations.ts'
import { listHoldingCompanies, listLinesOfBusiness, listOrganisations, listDepartments, listSubDepartments, listSections, listSubSections, listFunctions, listSubFunctions, listGrades, listEmployeeTypes, listWorkLocations, listCostCenters } from '../../api/masterData.ts'
import type { LeaveApplicabilityField } from '../../api/leaveConfiguration.ts'
import { toApiError, type ApiError } from '../../api/errors.ts'
import { MAX_PAGE_SIZE, type MasterLookup, type MasterLookupQuery, type PagedResult } from '../../api/types.ts'

type Fetcher = (query?: MasterLookupQuery, signal?: AbortSignal) => Promise<MasterLookup[]>
type LookupResult = { options: MasterLookup[]; error?: ApiError }

async function loadLookupPages(fetchPage: (page: number) => Promise<PagedResult<MasterLookup>>) {
  const options: MasterLookup[] = []
  for (let page = 1; ; page++) {
    const result = await fetchPage(page)
    options.push(...result.items)
    if (!result.hasNextPage) return options
  }
}

const lookupFetchers = {
  holdingCompanyId: listHoldingCompanies,
  lobId: listLinesOfBusiness,
  organisationId: listOrganisations,
  departmentId: listDepartments,
  subDepartmentId: listSubDepartments,
  sectionId: listSections,
  subSectionId: listSubSections,
  functionId: listFunctions,
  subFunctionId: listSubFunctions,
  gradeId: listGrades,
  designationId: (query, signal) => loadLookupPages(page => listDesignations({ page, pageSize: MAX_PAGE_SIZE, isActive: query?.isActive }, signal)),
  employeeTypeId: listEmployeeTypes,
  countryLocationId: (query, signal) => loadLookupPages(page => listCountries({ page, pageSize: MAX_PAGE_SIZE, isActive: query?.isActive }, signal)),
  workLocationId: listWorkLocations,
  costCenterId: listCostCenters,
} satisfies Record<LeaveApplicabilityField, Fetcher>

export const applicabilityDimensions: Array<{ key: LeaveApplicabilityField; label: string; parent?: LeaveApplicabilityField }> = [
  { key: 'holdingCompanyId', label: 'Holding Company' },
  { key: 'lobId', label: 'LOB', parent: 'holdingCompanyId' },
  { key: 'organisationId', label: 'Organization' },
  { key: 'departmentId', label: 'Department' },
  { key: 'subDepartmentId', label: 'Sub Department', parent: 'departmentId' },
  { key: 'sectionId', label: 'Section', parent: 'subDepartmentId' },
  { key: 'subSectionId', label: 'Sub Section', parent: 'sectionId' },
  { key: 'functionId', label: 'Function' },
  { key: 'subFunctionId', label: 'Sub Function', parent: 'functionId' },
  { key: 'gradeId', label: 'Grade' },
  { key: 'designationId', label: 'Designation' },
  { key: 'employeeTypeId', label: 'Employee Type' },
  { key: 'countryLocationId', label: 'Country' },
  { key: 'workLocationId', label: 'Work Location' },
  { key: 'costCenterId', label: 'Cost Center' },
]

export async function loadApplicabilityLookups(signal: AbortSignal): Promise<Partial<Record<LeaveApplicabilityField, LookupResult>>> {
  const lookups = await Promise.all(applicabilityDimensions.map(async ({ key }) => {
    try {
      return [key, { options: await lookupFetchers[key]({ activeOnly: false }, signal) }] as const
    } catch (error) {
      return [key, { options: [], error: toApiError(error) }] as const
    }
  }))
  return Object.fromEntries(lookups)
}

