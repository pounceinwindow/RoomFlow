export type User = { id: string; displayName: string; role: string }
export type Room = { id: string; name: string; floor: number; capacity: number; equipment: string[]; x: number; y: number; isActive: boolean; customValuesJson: string }
export type Booking = { id: string; title: string; startUtc: string; endUtc: string; status: string; roomId: string; roomName: string; organizerId: string; checkedInAtUtc?: string; seriesId?: string }
export type Field = { id: string; target: string; key: string; label: string; type: string; required: boolean; options: string[]; conditionKey?: string; conditionValue?: string; version: number }
export type Suggestion = { roomId: string; roomName: string; startUtc: string; endUtc: string; score: number; reasons: string[] }
export type WaitEntry = { id: string; title: string; startUtc: string; endUtc: string; roomId?: string; status: string }
export type Offer = { id: string; waitEntryId: string; roomId: string; expiresAtUtc: string; status: string }
export type Notification = { id: string; text: string; createdAtUtc: string; isRead: boolean }

export const token = () => localStorage.getItem('roomflow_token') || ''
export async function api<T>(path: string, init: RequestInit = {}): Promise<T> {
  const session = token()
  const response = await fetch(`/api${path}`, {
    ...init,
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${session}`, ...init.headers }
  })
  if (response.status === 401 && path !== '/auth/login' && session && session === token()) {
    localStorage.removeItem('roomflow_token')
    location.reload()
  }
  if (!response.ok) {
    const body = await response.json().catch(() => ({}))
    throw new Error(body.error || `Ошибка ${response.status}`)
  }
  const body = await response.text()
  return body ? JSON.parse(body) as T : undefined as T
}
export const post = <T>(path: string, body: unknown) => api<T>(path, { method: 'POST', body: JSON.stringify(body) })
export const patch = <T>(path: string, body: unknown) => api<T>(path, { method: 'PATCH', body: JSON.stringify(body) })
export const format = (iso: string) => new Date(iso).toLocaleString('ru-RU', { dateStyle: 'medium', timeStyle: 'short' })
export function toUtc(local: string, minutesLater = 0) {
  const timestamp = new Date(local).getTime() + minutesLater * 60_000
  return new Date(timestamp).toISOString()
}
