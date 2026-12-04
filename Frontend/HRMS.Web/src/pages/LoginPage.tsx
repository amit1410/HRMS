import { useEffect, useMemo, useState, type CSSProperties, type FormEvent, type ReactNode } from 'react'
import { Link, Navigate, useLocation, useNavigate } from 'react-router-dom'
import { ApiError, hasFieldErrors, toApiError } from '../api/errors.ts'
import { session } from '../api/session.ts'
import { useAuth } from '../auth/useAuth.ts'
import { FullPageSpinner, Spinner } from '../components/Spinner.tsx'
import { useDocumentTitle } from '../hooks/useDocumentTitle.ts'
import { useTenantBranding } from '../hooks/useTenantBranding.ts'

export function LoginPage() {
  useDocumentTitle('Sign in')
  const { status, login } = useAuth(); const navigate = useNavigate(); const location = useLocation()
  const { branding, isLoading: brandingLoading, error: brandingError } = useTenantBranding()
  const [adminSignIn, setAdminSignIn] = useState(false)
  const rememberedIdentifier = readRememberedIdentifier()
  const [identifier, setIdentifier] = useState(rememberedIdentifier?.identifier ?? ''); const [password, setPassword] = useState(''); const [passwordVisible, setPasswordVisible] = useState(false)
  const [error, setError] = useState<ApiError | null>(null); const [submitting, setSubmitting] = useState(false); const calendarDate = useLocalCalendarDate()
  const workspaceStyle = useMemo<CSSProperties | undefined>(() => branding?.primaryColor ? { '--ws-accent': branding.primaryColor } as CSSProperties : undefined, [branding?.primaryColor])
  if (status === 'restoring') return <FullPageSpinner label="Restoring your session…" />
  if (status === 'authenticated') return <Navigate to={redirectTarget(location.state)} replace />
  if (brandingLoading) return <div className="login-page" style={workspaceStyle}><FullPageSpinner label="Loading workspace…" /></div>
  if (brandingError && !branding) {
    const notFound = brandingError.status === 404
    return <Unavailable title={notFound ? 'Workspace not found' : 'Workspace unavailable'} subtitle={notFound ? 'There is no organization at this address.' : "We couldn't load this workspace's sign-in page."} error={notFound ? 'Check the address you used, or ask your administrator for the correct workspace URL.' : brandingError.message || 'Unable to connect to the server. Please try again later.'} style={workspaceStyle} />
  }
  const displayName = branding?.displayName || 'HRMS'; const fieldError = (field: string) => error?.fieldErrors[field]
  const loginMode = adminSignIn ? 'EmailOnly' : branding?.loginIdentifierMode ?? 'EmailOrEmployeeCode'; const identifierLabel = loginMode === 'EmailOnly' ? 'Email' : loginMode === 'EmployeeCodeOnly' ? 'Employee Code' : 'Email or Employee Code'; const identifierPlaceholder = loginMode === 'EmailOnly' ? 'name@company.com' : loginMode === 'EmployeeCodeOnly' ? 'ANV_1001' : 'name@company.com or ANV_1001'
  async function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (submitting) return

    const trimmedIdentifier = identifier.trim()
    const fieldErrors: Record<string, string> = {}
    if (!trimmedIdentifier) {
      fieldErrors.identifier = loginMode === 'EmailOnly'
        ? 'Email is required.'
        : loginMode === 'EmployeeCodeOnly'
          ? 'Employee Code is required.'
          : 'Email or Employee Code is required.'
    }
    if (!password) fieldErrors.password = 'Password is required.'
    if (Object.keys(fieldErrors).length > 0) {
      setError(new ApiError('Validation failed.', { fieldErrors }))
      return
    }

    setSubmitting(true)
    setError(null)
    try {
      const rememberMe = (event.currentTarget.elements.namedItem('rememberMe') as HTMLInputElement | null)?.checked ?? false
      session.setRememberMe(rememberMe)
      await login({ identifier: trimmedIdentifier, password, ...(adminSignIn && { adminSignIn }) })
      saveRememberedIdentifier(trimmedIdentifier, rememberMe)
      navigate(redirectTarget(location.state), { replace: true })
    } catch (caught) {
      setError(toApiError(caught))
    } finally {
      setSubmitting(false)
    }
  }
  const month = calendarDate.toLocaleString('en-US', { month: 'long' }).toUpperCase(); const day = String(calendarDate.getDate()).padStart(2, '0')
  return <div className="login-page" data-testid="login-page" style={workspaceStyle}><div className="login-layout">
    <section className="login-visual" aria-label={`${displayName} workspace`}><div className="login-glow login-glow-one" aria-hidden="true" /><div className="login-glow login-glow-two" aria-hidden="true" /><svg className="login-curves" viewBox="0 0 700 760" aria-hidden="true" focusable="false"><path d="M-40 170C150 80 180 300 390 220s180-100 360-30" /><path d="M-80 610c170-130 240 30 390-40s190-170 420-110" /></svg><div className="login-visual-content"><BrandMark displayName={displayName} logoUrl={branding?.logoUrl} /><div className="login-hero-copy"><p className="login-eyebrow">{displayName} workspace</p><h1>A better workday<br />starts here.</h1><p>Your people. Your workspace. Everything connected.</p>{branding?.welcomeMessage && <span className="login-welcome-note">{branding.welcomeMessage}</span>}</div><div className="login-decorations" aria-hidden="true"><div className="login-team-card"><div className="login-avatar">A</div><div><strong>People first</strong><span>Team workspace</span></div><span className="login-status-dot" /></div><div className="login-calendar-card"><div className="calendar-top"><span>{month}</span><strong>{day}</strong></div><div className="calendar-lines"><i /><i /><i /><i /><i /><i /></div><span className="calendar-check">✓</span></div><span className="login-check check-one">✓</span><span className="login-check check-two">✓</span><span className="login-spark spark-one">✦</span><span className="login-spark spark-two">✦</span></div></div><p className="login-visual-footer">Built around your people</p></section>
    <section className="login-form-panel"><div className="login-form-wrap"><div className="login-workspace-badge">{displayName.toUpperCase()} WORKSPACE</div><div className="login-form-heading"><h2>{adminSignIn ? 'Admin sign-in' : 'Welcome back'}</h2><p>Sign in to your organization workspace.</p></div>{error && !hasFieldErrors(error) && <p className="form-error login-error" role="alert">{error.message}</p>}<form className="login-form" onSubmit={onSubmit} noValidate><LoginField id="identifier" label={identifierLabel} type={loginMode === 'EmailOnly' ? 'email' : 'text'} value={identifier} onChange={setIdentifier} autoComplete="username" placeholder={identifierPlaceholder} error={fieldError('identifier')} icon={<EmailIcon />} /><LoginField id="password" label="Password" type={passwordVisible ? 'text' : 'password'} value={password} onChange={setPassword} autoComplete="current-password" placeholder="Enter your password" error={fieldError('password')} icon={<LockIcon />} trailing={<button type="button" className="password-toggle" onClick={() => setPasswordVisible((visible) => !visible)} aria-label={passwordVisible ? 'Hide password' : 'Show password'}>{passwordVisible ? <EyeOffIcon /> : <EyeIcon />}</button>} /><div className="login-form-options"><label className="login-remember"><input type="checkbox" name="rememberMe" defaultChecked={rememberedIdentifier !== null} /> <span>Remember Me</span></label>{branding?.passwordRecoveryEnabled !== false && <Link className="forgot-password-button" to="/forgot-password" aria-label="Forgot password">Forgot password?</Link>}</div><button type="submit" className="login-submit" disabled={submitting}>{submitting ? <Spinner size={17} label="Signing in…" /> : <><span>Sign in</span><ArrowIcon /></>}</button></form><button type="button" className="forgot-password-button" disabled={submitting} onClick={() => { setAdminSignIn(!adminSignIn); setIdentifier(''); setPassword(''); setError(null) }}>{adminSignIn ? 'Employee sign-in' : 'Admin sign-in by email'}</button><p className="login-form-footer">Need access? Contact your HR administrator.</p></div></section>
  </div></div>
}

function Unavailable({ title, subtitle, error, style }: { title: string; subtitle: string; error: string; style?: CSSProperties }) { return <div className="login-page" style={style}><div className="login-card"><BrandMark displayName="HRMS" /><h1 className="login-title">{title}</h1><p className="login-subtitle">{subtitle}</p><p className="form-error" role="alert">{error}</p></div></div> }
function BrandMark({ displayName, logoUrl }: { displayName: string; logoUrl?: string | null }) { return <div className="login-tenant-brand">{logoUrl ? <img className="login-logo" src={logoUrl} alt={displayName} width={48} height={48} /> : <span className="login-mark" aria-hidden="true">HR</span>}<span>{displayName}</span></div> }
const REMEMBERED_IDENTIFIER_KEY = 'hrms.rememberedIdentifier.v1'
function readRememberedIdentifier(): { identifier: string } | null { try { const identifier = window.localStorage.getItem(REMEMBERED_IDENTIFIER_KEY); return identifier ? { identifier } : null } catch { return null } }
function saveRememberedIdentifier(identifier: string, rememberMe: boolean): void { try { if (rememberMe) window.localStorage.setItem(REMEMBERED_IDENTIFIER_KEY, identifier); else window.localStorage.removeItem(REMEMBERED_IDENTIFIER_KEY) } catch { /* Browser autofill remains available when storage is unavailable. */ } }
function LoginField({ id, label, type, value, onChange, autoComplete, placeholder, error, icon, trailing }: { id: string; label: string; type: 'email' | 'password' | 'text'; value: string; onChange: (value: string) => void; autoComplete: string; placeholder: string; error?: string; icon: ReactNode; trailing?: ReactNode }) { return <div className="login-field"><label htmlFor={id}>{label}</label><div className="login-input-wrap">{icon}<input id={id} name={id} type={type} value={value} onChange={(event) => onChange(event.target.value)} autoComplete={autoComplete} placeholder={placeholder} required aria-invalid={error ? true : undefined} aria-describedby={error ? `${id}-error` : undefined} />{trailing}</div>{error && <p className="field-error" id={`${id}-error`}>{error}</p>}</div> }
function EmailIcon() { return <svg className="login-input-icon" viewBox="0 0 24 24" aria-hidden="true"><path d="M4 6.5h16v11H4zM4 7l8 6 8-6" /></svg> }
function LockIcon() { return <svg className="login-input-icon" viewBox="0 0 24 24" aria-hidden="true"><rect x="5" y="10" width="14" height="10" rx="2" /><path d="M8 10V7a4 4 0 0 1 8 0v3M12 14v2" /></svg> }
function EyeIcon() { return <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M2.5 12s3.5-5 9.5-5 9.5 5 9.5 5-3.5 5-9.5 5-9.5-5-9.5-5Z" /><circle cx="12" cy="12" r="2.5" /></svg> }
function EyeOffIcon() { return <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m3 3 18 18M10.6 7.3A10.8 10.8 0 0 1 12 7c6 0 9.5 5 9.5 5a17 17 0 0 1-3.2 3.3M6.5 6.8C3.9 8.4 2.5 12 2.5 12s3.5 5 9.5 5c1.1 0 2.1-.2 3-.5" /><path d="M9.9 9.9a3 3 0 0 0 4.2 4.2" /></svg> }
function ArrowIcon() { return <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M5 12h13M13 6l6 6-6 6" /></svg> }
function useLocalCalendarDate(): Date { const [date, setDate] = useState(() => new Date()); useEffect(() => { let timer: ReturnType<typeof setTimeout>; const schedule = () => { const now = new Date(); const nextMidnight = new Date(now); nextMidnight.setHours(24, 0, 0, 0); timer = setTimeout(() => { setDate(new Date()); schedule() }, Math.max(1000, nextMidnight.getTime() - now.getTime())) }; const refresh = () => { if (document.visibilityState === 'visible') setDate(new Date()) }; schedule(); document.addEventListener('visibilitychange', refresh); return () => { clearTimeout(timer); document.removeEventListener('visibilitychange', refresh) } }, []); return date }
function redirectTarget(state: unknown): string { const from = (state as { from?: { pathname?: unknown } } | null)?.from?.pathname; if (typeof from !== 'string' || !from.startsWith('/') || from.startsWith('//') || from === '/login') return '/dashboard'; return from }
