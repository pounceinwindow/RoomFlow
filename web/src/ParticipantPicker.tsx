import { useEffect, useState } from 'react'
import { api, type User } from './api'

type Props = { label: string; selected: string[]; onChange: (ids: string[]) => void }

export function ParticipantPicker({ label, selected, onChange }: Props) {
  const [users, setUsers] = useState<Pick<User, 'id' | 'displayName'>[]>([])
  const [error, setError] = useState('')

  useEffect(() => {
    const abort = new AbortController()
    api<typeof users>('/auth/users', { signal: abort.signal })
      .then(setUsers)
      .catch(e => { if (!abort.signal.aborted) setError(e.message) })
    return () => abort.abort()
  }, [])

  return <label>{label}
    <select multiple size={Math.min(5, Math.max(2, users.length))} value={selected}
      onChange={event => onChange(Array.from(event.target.selectedOptions, option => option.value))}>
      {users.map(user => <option key={user.id} value={user.id}>{user.displayName}</option>)}
    </select>
    {error ? <small role="alert">{error}</small> : <small>Удерживайте Ctrl или ⌘ для выбора нескольких коллег</small>}
  </label>
}
