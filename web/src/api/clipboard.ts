import {query, request, send} from './client'
import {deviceRoute} from './devices'
import type {Page} from './types'

export interface ClipboardRecord {
  id: string
  deviceId: string
  event: string
  occurredAt: string
  recordedAt: string
  content: string | null
}

function recordsRoute(deviceId: string) {
  return deviceRoute(deviceId) + '/clipboard/records'
}

export const clipboardSearchLimit = 200

export function readClipboardRecords(deviceId: string, cursor: string | undefined, signal: AbortSignal, search: string) {
  const route = recordsRoute(deviceId)
  const page = {limit: 50, cursor}
  return search
    ? send<Page<ClipboardRecord>>(route + '/search', 'POST', {...page, query: search}, {signal})
    : request<Page<ClipboardRecord>>(query(route, page), {signal})
}

export function readClipboardRecord(deviceId: string, id: string, signal: AbortSignal) {
  return request<ClipboardRecord>(recordsRoute(deviceId) + '/' + encodeURIComponent(id), {signal})
}
