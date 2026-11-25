import { useEffect, useState } from 'react'
import { api, type Room } from './api'

type Meeting = { id: string; title: string; startUtc: string; endUtc: string }
const time = new Intl.DateTimeFormat('ru-RU', { hour: '2-digit', minute: '2-digit' })

export function RoomSchedule({ revision }: { revision: number }) {
  const [rooms, setRooms] = useState<Room[]>([])
  const [room, setRoom] = useState('')
  const [day, setDay] = useState(() => {
    const now = new Date()
    return new Date(now.getTime() - now.getTimezoneOffset() * 60_000).toISOString().slice(0, 10)
  })
  const [meetings, setMeetings] = useState<Meeting[] | null>(null)
  const [error, setError] = useState('')
  useEffect(() => {
    api<Room[]>('/rooms').then(data => {
      const active = data.filter(item => item.isActive)
      setRooms(active)
      setRoom(active[0]?.id ?? '')
    }).catch(e => setError(e.message))
  }, [])
  useEffect(() => {
    if (!room || !day) return
    const abort = new AbortController()
    const start = new Date(day + 'T00:00:00')
    const end = new Date(start)
    end.setDate(end.getDate() + 1)
    const query = new URLSearchParams({ dateUtc: start.toISOString(), untilUtc: end.toISOString() })
    api<Meeting[]>(`/rooms/${room}/schedule?${query}`, { signal: abort.signal })
      .then(data => { setMeetings(data); setError('') })
      .catch(e => { if (!abort.signal.aborted) setError(e.message) })
    return () => abort.abort()
  }, [room, day, revision])
  return <section className="card stack">
    <h2>Расписание комнаты</h2>
    <div className="form-grid">
      <label>Переговорная<select value={room} onChange={e => { setRoom(e.target.value); setMeetings(null) }}>
        {rooms.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
      </select></label>
      <label>День расписания<input type="date" value={day} onChange={e => { setDay(e.target.value); setMeetings(null) }} /></label>
    </div>
    {error ? <p className="error">{error}</p> : day && room && (meetings === null ? <p>Загрузка…</p> :
      meetings.length ? meetings.map(m => <div key={m.id} className="list-row">
        <strong>{time.format(new Date(m.startUtc))} – {time.format(new Date(m.endUtc))}</strong>
        <span>{m.title}</span>
      </div>) : <p>В этот день встреч нет.</p>)}
  </section>
}
