import { platformApi, request } from './platformClient.ts'
import type { ApiResponse } from './types.ts'

export type DatabaseProvider = 'SqlServer' | 'MySql'
export type TenantStatus = 'Active' | 'Inactive' | 'Suspended'

export interface PlatformTenant {
  id: string
  tenantCode: string
  tenantName: string
  host: string
  databaseProvider: DatabaseProvider
  shardKey: string
  status: TenantStatus
  webUrl: string
  email?: string | null
  phone?: string | null
  address?: string | null
}

export interface PlatformTenantOnboardingResult extends PlatformTenant {
  initialAdminEmail?: string | null
  developmentTemporaryPassword?: string | null
}

export interface CreatePlatformTenantRequest {
  tenantName: string
  tenantCode: string
  host: string
  databaseProvider: DatabaseProvider
  shardKey: string
  email?: string
  phone?: string
  address?: string
  firstName: string
  lastName: string
  initialAdminEmail: string
}

export interface UpdateInactivePlatformTenantRequest {
  tenantName: string
  host: string
  email?: string
  phone?: string
  address?: string
}

export interface RetryPlatformTenantRequest {
  firstName: string
  lastName: string
  initialAdminEmail: string
}

export interface ResetTenantAdminPasswordResponse {
  tenantId: string
  tenantCode: string
  tenantName: string
  adminEmail: string
  temporaryPassword: string
  message: string
}

export function listPlatformTenants(signal?: AbortSignal) {
  return request<PlatformTenant[]>(() => platformApi.get<ApiResponse<PlatformTenant[]>>('/api/platform/tenants', { signal }))
}

export function getPlatformTenant(id: string) {
  return request<PlatformTenant>(() => platformApi.get<ApiResponse<PlatformTenant>>(`/api/platform/tenants/${id}`))
}

export function createPlatformTenant(body: CreatePlatformTenantRequest) {
  return request<PlatformTenantOnboardingResult>(() => platformApi.post<ApiResponse<PlatformTenantOnboardingResult>>('/api/platform/tenants', body))
}

export function updatePlatformTenant(id: string, body: UpdateInactivePlatformTenantRequest) {
  return request<PlatformTenant>(() => platformApi.put<ApiResponse<PlatformTenant>>(`/api/platform/tenants/${id}`, body))
}

/** @deprecated Use updatePlatformTenant; metadata edits are supported for active and inactive tenants. */
export const updateInactivePlatformTenant = updatePlatformTenant

export function activatePlatformTenant(id: string) {
  return request<PlatformTenant>(() => platformApi.post<ApiResponse<PlatformTenant>>(`/api/platform/tenants/${id}/activate`))
}

export function deactivatePlatformTenant(id: string) {
  return request<PlatformTenant>(() => platformApi.post<ApiResponse<PlatformTenant>>(`/api/platform/tenants/${id}/deactivate`))
}

export function retryPlatformTenant(id: string, body: RetryPlatformTenantRequest) {
  return request<PlatformTenantOnboardingResult>(() => platformApi.post<ApiResponse<PlatformTenantOnboardingResult>>(`/api/platform/tenants/${id}/retry-provisioning`, body))
}

export function resetTenantAdminPassword(id: string, adminEmail?: string) {
  return request<ResetTenantAdminPasswordResponse>(() => platformApi.post<ApiResponse<ResetTenantAdminPasswordResponse>>(`/api/platform/tenants/${id}/reset-admin-password`, { adminEmail: adminEmail || null }))
}
