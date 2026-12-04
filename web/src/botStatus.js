import { computed, reactive } from 'vue'
import api from './api'

export const botStatus = reactive({ data: {}, stale: true, panelOnline: null })

export const panelAvailability = computed(() => {
  if (botStatus.panelOnline === null) return { type: 'info', text: '状态待更新' }
  return botStatus.panelOnline ? { type: 'success', text: '在线' } : { type: 'warning', text: '暂不可用' }
})

export const botReadiness = computed(() => {
  if (botStatus.stale) return { state: 'unknown', type: 'info', text: '状态待更新' }
  return botStatus.data.isConnected
    ? { state: 'online', type: 'success', text: '已就绪' }
    : { state: 'offline', type: 'warning', text: '未就绪' }
})

let latestRequest = 0
let pushRevision = 0

export async function refreshBotStatus(signal) {
  const request = ++latestRequest
  const revision = pushRevision
  try {
    const { data } = await api.get('/status', { signal, skipErrorMessage: true })
    if (signal?.aborted || request !== latestRequest) return
    botStatus.panelOnline = data.panelOnline ?? true
    if (revision === pushRevision) {
      botStatus.data = data
      botStatus.stale = false
    } else {
      botStatus.data = { ...data, isConnected: botStatus.data.isConnected }
    }
  } catch {
    if (signal?.aborted || request !== latestRequest) return
    botStatus.panelOnline = false
    if (revision === pushRevision) botStatus.stale = true
  }
}

export function updateBotConnection(connected) {
  pushRevision++
  botStatus.data.isConnected = connected
  botStatus.stale = false
}
