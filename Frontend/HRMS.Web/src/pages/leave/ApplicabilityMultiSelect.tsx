import { useEffect, useLayoutEffect, useRef, useState, type FocusEvent, type RefObject } from 'react'
import { createPortal } from 'react-dom'
import type { ApiError } from '../../api/errors.ts'
import { formatMasterLookup } from '../../api/masterData.ts'
import type { MasterLookup } from '../../api/types.ts'

interface Props {
  id: string
  label: string
  options: MasterLookup[]
  selectedIds: string[]
  onChange: (ids: string[]) => void
  readOnly: boolean
  loading: boolean
  error?: ApiError
  retry: () => void
  removed?: string[]
  incompatible?: string[]
  needsChoice?: boolean
  boundaryRef?: RefObject<HTMLElement | null>
}

export function ApplicabilityMultiSelect({ id, label, options, selectedIds, onChange, readOnly, loading, error, retry, removed, incompatible, needsChoice, boundaryRef }: Props) {
  const [open, setOpen] = useState(false)
  const [search, setSearch] = useState('')
  const inputRef = useRef<HTMLInputElement>(null)
  const fieldRef = useRef<HTMLDivElement>(null)
  const popupRef = useRef<HTMLDivElement>(null)
  const expanded = open && !readOnly
  const popupId = `${id}-options`
  const hintId = `${id}-hint`
  const hasHint = needsChoice || Boolean(removed?.length || incompatible?.length)
  const selection = new Set(selectedIds)
  const names = new Map(options.map(option => [option.id, formatMasterLookup(option)]))
  const display = selectedIds.length ? selectedIds.map(value => names.get(value) ?? 'Saved selection').join(', ')
    : needsChoice ? '' : 'All'
  const filtered = options.filter(option => (option.isActive || selection.has(option.id)) &&
    formatMasterLookup(option).toLowerCase().includes(search.trim().toLowerCase()))

  useLayoutEffect(() => {
    if (!expanded) return
    function positionMenu() {
      const field = inputRef.current?.getBoundingClientRect()
      const popup = popupRef.current
      if (!field?.width || !popup) return
      const footer = boundaryRef?.current?.getBoundingClientRect()
      const limit = footer && footer.bottom > 0 ? Math.min(window.innerHeight, footer.top) : window.innerHeight
      const gap = 4
      const aboveSpace = Math.min(field.top, limit) - gap
      const belowSpace = limit - field.bottom - gap
      const openAbove = belowSpace < 240 && aboveSpace > belowSpace
      popup.style.left = `${field.left}px`
      popup.style.width = `${field.width}px`
      popup.style.maxHeight = `${Math.max(0, Math.min(240, openAbove ? aboveSpace : belowSpace))}px`
      popup.style.top = openAbove ? 'auto' : `${field.bottom + gap}px`
      popup.style.bottom = openAbove ? `${window.innerHeight - aboveSpace}px` : 'auto'
      popup.style.visibility = field.bottom <= 0 || field.top >= limit ? 'hidden' : 'visible'
    }
    positionMenu()
    window.addEventListener('scroll', positionMenu, true)
    window.addEventListener('resize', positionMenu)
    return () => {
      window.removeEventListener('scroll', positionMenu, true)
      window.removeEventListener('resize', positionMenu)
    }
  }, [boundaryRef, expanded])

  function inside(target: EventTarget | null) {
    return target instanceof Node && (fieldRef.current?.contains(target) || popupRef.current?.contains(target))
  }

  function close() {
    setOpen(false)
    setSearch('')
  }

  useEffect(() => {
    if (!expanded) return
    function onPointerDown(event: PointerEvent) { if (!inside(event.target)) close() }
    document.addEventListener('pointerdown', onPointerDown)
    return () => document.removeEventListener('pointerdown', onPointerDown)
  }, [expanded])

  function onBlur(event: FocusEvent) {
    if (!inside(event.relatedTarget)) close()
  }

  function escapeMenu() {
    inputRef.current?.focus()
    close()
  }

  return <div className="field">
    <label htmlFor={id}>{label}</label>
    <div ref={fieldRef} className="supervisor-field master-dropdown-with-button" onBlur={onBlur}>
      <input ref={inputRef} id={id} type="text" className="input" role="combobox" autoComplete="off"
        aria-haspopup="dialog" aria-expanded={expanded} aria-controls={expanded ? popupId : undefined}
        aria-describedby={hasHint ? hintId : undefined} aria-invalid={needsChoice || undefined}
        value={expanded ? search : display} title={expanded ? undefined : display}
        placeholder={expanded ? 'Search by code or name' : 'Choose values or Select all'} disabled={readOnly}
        onFocus={() => setOpen(true)} onClick={() => setOpen(true)} onChange={event => { setSearch(event.target.value); setOpen(true) }}
        onKeyDown={event => {
          if (event.key === 'Escape' && expanded) { event.preventDefault(); close() }
          if (event.key === 'ArrowDown' || (event.key === 'Tab' && !event.shiftKey && expanded)) {
            event.preventDefault()
            setOpen(true)
            requestAnimationFrame(() => popupRef.current?.querySelector('input')?.focus())
          }
        }} />
      <button className="master-dropdown-toggle" type="button" tabIndex={-1} disabled={readOnly}
        aria-label={`${expanded ? 'Hide' : 'Show'} ${label} options`} aria-expanded={expanded}
        aria-controls={expanded ? popupId : undefined} onMouseDown={event => event.preventDefault()}
        onClick={() => { if (expanded) close(); else { inputRef.current?.focus(); setOpen(true) } }}>
        <span aria-hidden="true">▾</span>
      </button>
    </div>
    {hasHint && <p id={hintId} className={needsChoice ? 'field-error' : 'field-hint'} role="status">
      {removed?.length ? `Removed ${removed.join(', ')} after the parent selection changed. ` : ''}
      {incompatible?.length ? `Review incompatible selections: ${incompatible.join(', ')}. ` : ''}
      {needsChoice ? 'Choose new values or explicitly select All before saving.' : ''}
    </p>}
    {expanded && createPortal(<div ref={popupRef} id={popupId} className="supervisor-field-list master-dropdown-list"
      role="dialog" aria-label={`${label} options`} onBlur={onBlur}
      onKeyDown={event => {
        if (event.key === 'Escape') { event.preventDefault(); escapeMenu() }
        if (event.key === 'Tab' && event.shiftKey && event.target === popupRef.current?.querySelector('input')) {
          event.preventDefault()
          inputRef.current?.focus()
        }
      }}>
      <label className="master-multi-select-option master-multi-select-all">
        <input type="checkbox" checked={selectedIds.length === 0 && !needsChoice} onChange={() => onChange([])} />
        <span>Select all</span>
      </label>
      {loading ? <div className="master-dropdown-status" role="status">Loading options…</div>
        : error ? <div className="master-dropdown-status" role="status">
          {error.isForbidden ? 'You do not have permission to view these options.'
            : error.isUnauthorized ? 'Sign in again to load options.' : 'Unable to load options.'}
          {!error.isForbidden && !error.isUnauthorized && <button type="button" className="button button-link" onClick={retry}>Retry</button>}
        </div>
        : filtered.length === 0 ? <div className="master-dropdown-status" role="status">{search.trim() ? 'No options match your search.' : 'No options available.'}</div>
        : filtered.map(option => <label key={option.id} className="master-multi-select-option">
          <input type="checkbox" checked={selection.has(option.id)} onChange={event => onChange(event.target.checked
            ? [...selectedIds, option.id] : selectedIds.filter(value => value !== option.id))} />
          <span>{formatMasterLookup(option)}{!option.isActive && <small> (Inactive)</small>}</span>
        </label>)}
    </div>, document.body)}
  </div>
}
