<template>
  <el-card shadow="never" class="chat-history-card">
    <div class="chat-workspace">
      <aside class="chat-groups" aria-label="群聊列表">
        <div class="groups-heading"><h2>群聊</h2><span>{{ groups.length }}</span></div>
        <el-input v-model="groupSearch" placeholder="查找群聊" aria-label="查找群聊" :prefix-icon="Search" clearable size="small" class="group-search" />
        <div class="group-list">
          <button type="button" class="group-button all-groups" :aria-pressed="!groupId" @click="selectGroup('')"><el-icon aria-hidden="true"><Collection /></el-icon><span><b>全部记录</b><small>群聊与已保存的私聊</small></span></button>
          <button v-for="group in filteredGroups" :key="group.groupOpenId" type="button" class="group-button" :aria-pressed="groupId === group.groupOpenId" :title="group.name || group.qqName || group.groupOpenId" @click="selectGroup(group.groupOpenId)"><span class="group-avatar" aria-hidden="true">{{ (group.name || group.qqName || '群').slice(-1) }}</span><span><b>{{ group.name || group.qqName || shortId(group.groupOpenId) }}</b><small>{{ groupSummary(group.config) }}</small></span></button>
          <p v-if="groupSearch && !filteredGroups.length" class="group-empty">未找到对应群聊</p>
        </div>
        <div v-if="groupsError" class="group-empty"><p>暂时无法读取群列表</p><el-button link type="primary" size="small" @click="loadGroups">重试</el-button></div>
        <p class="group-note">消息与决策，围绕同一个群展开。</p>
      </aside>
      <section class="chat-conversation" aria-label="聊天记录">
        <header class="conversation-heading"><div><h2>{{ selectedGroup?.name || selectedGroup?.qqName || (groupId ? shortId(groupId) : '全部记录') }}</h2><p>{{ groupDescription }}</p></div><el-tag v-if="selectedGroup?.config?.isEnabled === false" type="info" size="small">群聊已停用</el-tag><el-tag v-else-if="selectedGroup?.config?.aiProactiveEnabled" size="small">群级择机已开启</el-tag></header>
        <div class="mobile-group-picker"><el-select :model-value="groupId" placeholder="选择群聊" aria-label="选择群聊" filterable @change="selectGroup"><el-option label="全部记录" value="" /><el-option v-for="group in groups" :key="group.groupOpenId" :value="group.groupOpenId" :label="group.name || group.qqName || shortId(group.groupOpenId)" /></el-select></div>
        <div v-if="groupsError" class="mobile-groups-error" role="status"><span>暂时无法读取群列表</span><el-button link type="primary" size="small" @click="loadGroups">重试</el-button></div>
        <div class="chat-toolbar">
          <div class="source-filters" role="group" aria-label="消息来源"><button v-for="option in sources" :key="option.value" type="button" :aria-pressed="source === option.value" @click="setSource(option.value)">{{ option.label }}</button></div>
          <div class="chat-live"><el-switch v-model="live" aria-label="实时更新" @change="toggleLive" /><span>{{ live ? connOk ? '实时更新' : '连接中' : '已暂停' }}</span><el-button size="small" :loading="loading" @click="refreshLatest">刷新</el-button></div>
        </div>
        <form class="chat-search" role="search" @submit.prevent="applySearch"><el-input v-model="searchInput" aria-label="查找聊天记录" placeholder="查找内容、发送者或决策理由" :prefix-icon="Search" maxlength="200" clearable @clear="applySearch" /><el-button native-type="submit" :loading="loading">查找</el-button></form>
        <div v-if="keyword" class="search-summary" role="status"><span v-if="loadError">查找“{{ keyword }}”失败，请重试</span><span v-else>{{ total === null ? `正在查找“${keyword}”…` : `查找“${keyword}” · 共 ${total} 条记录` }}</span><el-button v-if="loadError" link type="primary" size="small" @click="loadCurrent()">重试</el-button><el-button link type="primary" size="small" @click="clearSearch">清除查找</el-button></div>
        <div v-if="hasNew" class="new-message-notice" role="status"><span>有新的消息或评估记录</span><el-button link type="primary" size="small" @click="refreshLatest">查看新记录</el-button></div>
        <el-alert v-if="loadError" title="聊天记录暂时无法读取，请刷新重试。" type="warning" :closable="false" show-icon class="history-error" />
        <div ref="stream" v-loading="loading" class="conversation-stream" aria-label="会话内容" :aria-busy="loading" @scroll="onScroll">
          <div v-if="!loading && !entries.length && !loadError" class="chat-empty"><span class="empty-brand" aria-hidden="true"></span><h3>{{ keyword ? '未找到匹配记录' : source ? '当前没有这类记录' : '还没有已保存的聊天记录' }}</h3><p>{{ keyword ? '可以更换关键词，或调整群聊与消息来源。' : '收到并保存消息后，会在这里按时间展示。' }}</p><el-button v-if="keyword || source" link type="primary" @click="showAll">查看全部记录</el-button><p v-if="source === 'observe' && !keyword" class="observe-help">如需回看普通群消息，请在群管理中选择“围观并记录全部消息”。</p></div>
          <template v-for="entry in entries" :key="entry.key">
            <div v-if="entry.kind === 'day'" class="chat-day"><span>{{ entry.label }}</span></div>
            <article v-else-if="entry.kind === 'decision'" class="decision-event"><el-icon aria-hidden="true"><Clock /></el-icon><time>{{ chatTime(entry.createdAt) }}</time><el-tag :type="runtimeType(entry.outcome)" size="small">{{ runtimeLabel(entry.outcome) }}</el-tag><span v-if="!groupId" class="event-group">{{ entry.groupName || shortId(entry.groupId) }}</span><span class="event-reason"><HighlightedText :text="entry.reason || entry.topic || ''" :keyword="keyword" /></span><el-button link type="primary" size="small" @click="openDetails(entry)">查看原因<el-icon aria-hidden="true"><ArrowRight /></el-icon></el-button></article>
            <article v-else class="chat-message" :class="{ 'bot-message': entry.isBotMessage }"><span class="sender-avatar" :class="{ 'bot-avatar': entry.isBotMessage }" aria-hidden="true">{{ entry.isBotMessage ? '' : senderName(entry).slice(-1) }}</span><div class="message-body"><div class="message-meta"><b><HighlightedText :text="senderName(entry)" :keyword="keyword" /></b><time :title="chatDateTime(entry.createdAt)">{{ chatTime(entry.createdAt) }}</time><router-link v-if="entry.scheduledRunId" :to="{ path:'/scheduled-tasks', query:{ run:entry.scheduledRunId, group:entry.groupId } }">定时任务</router-link><span v-else class="message-source">{{ chatKind(entry) }}</span><span v-if="!groupId" class="message-group">{{ entry.chatType === 1 ? '私聊' : entry.groupName || shortId(entry.groupId) }}</span></div><p class="message-text"><HighlightedText :text="entry.plainText || (entry.hasImage ? '[图片]' : '[空消息]')" :keyword="keyword" /></p><span v-if="entry.hasImage && entry.plainText" class="image-note">附图片</span><div v-if="entry.isBotMessage" class="message-bottom"><span><el-icon aria-hidden="true"><Check /></el-icon>已保存回复</span><el-button v-if="entry.isProactive || entry.decisionId" link type="primary" size="small" @click="openDetails(entry)">{{ entry.decisionId ? '接话详情' : '历史详情' }}<el-icon aria-hidden="true"><TopRight /></el-icon></el-button></div></div></article>
          </template>
        </div>
        <footer class="conversation-footer"><div><span v-if="keyword && loadError">查找失败，请重试</span><span v-else>{{ total === null ? (countFailed ? '总数暂无法统计' : hasMore ? '已显示最新记录 · 总数统计中…' : '记录总数统计中…') : `共 ${total} 条记录` }}</span><span>时间按北京时间显示</span></div><el-button v-if="keyword && loadError" link type="primary" size="small" @click="loadCurrent()">重试</el-button><el-pagination v-else-if="total !== null && total > pageSize" layout="prev, pager, next" :total="total" :page-size="pageSize" :current-page="page" :pager-count="5" prev-text="较新" next-text="更早" @current-change="onPage" /><el-button v-else-if="total === null && hasMore" link type="primary" size="small" @click="onPage(2)">更早<el-icon aria-hidden="true"><ArrowRight /></el-icon></el-button></footer>
      </section>
    </div>
  </el-card>
  <ChatDecisionDrawer v-model="drawerVisible" :entry="selectedEntry" />
</template>
<script setup>
import { ref, computed, nextTick, onMounted, onUnmounted } from 'vue'
import { Search, Collection, Clock, ArrowRight, TopRight, Check } from '@element-plus/icons-vue'
import { subscribeRealtime, realtimeState } from '../realtime'
import { LatestRequest, matchesChatMessage } from '../latestRequest'
import { chatTime, chatDateTime, chatKind, senderName, timelineEntries, groupSummary, groupRecordingNote, mergeTimelineMessage, advanceMessageSnapshot } from '../chatHistory'
import { runtimeLabel, runtimeType } from '../runtimeLabels'
import HighlightedText from '../components/HighlightedText.vue'
import ChatDecisionDrawer from '../components/ChatDecisionDrawer.vue'
import api from '../api'
const items = ref([]), groups = ref([]), groupId = ref(''), groupSearch = ref(''), source = ref('')
const searchInput = ref(''), keyword = ref(''), snapshot = ref(null)
const page = ref(1), total = ref(null), hasMore = ref(false), countFailed = ref(false), pageSize = 50
const loading = ref(false), loadError = ref(false), groupsError = ref(false)
const live = ref(true), hasNew = ref(false), following = ref(true), stream = ref(null)
const drawerVisible = ref(false), selectedEntry = ref(null)
const request = new LatestRequest(), countRequest = new LatestRequest(), groupRequest = new AbortController()
const connOk = computed(() => live.value && realtimeState.connected)
const sources = [{ value: '', label: '全部' }, { value: 'observe', label: '围观' }, { value: 'at', label: '被 @' }, { value: 'bot', label: 'Bot 应答' }, { value: 'proactive', label: 'Bot 插话' }, { value: 'scheduled', label: '定时任务' }, { value: 'decision', label: '评估记录' }]
const selectedGroup = computed(() => groups.value.find(group => group.groupOpenId === groupId.value))
const filteredGroups = computed(() => groups.value.filter(group => `${group.name || ''} ${group.qqName || ''} ${group.groupOpenId}`.toLocaleLowerCase().includes(groupSearch.value.toLocaleLowerCase())))
const groupDescription = computed(() => groupId.value ? groupRecordingNote(selectedGroup.value?.config) : '按时间查看已保存的消息与择机评估')
const entries = computed(() => timelineEntries(items.value))
const shortId = id => id ? `${id.slice(0, 8)}…` : '未记录群聊'
let unsubscribe = null, timer = null, countTimer = null, calibrationTimer = null, disposed = false
let pendingMessages = [], queuedRefresh = false, countRetries = 0
// 最近一次精确总数覆盖的快照，与展示用的实时快照分开维护。
// 快照外的新消息逐条去重，不能用“是否仍在当前页”判断是否已经计过数。
let countedSnapshot = null
const countedLiveMessages = new Set()
const applyTotal = (value, atSnapshot) => {
  total.value = Number.isInteger(value) ? value : null
  countedSnapshot = total.value === null ? null : atSnapshot
  countedLiveMessages.clear()
  if (total.value !== null) countRetries = 0
}
const countRetryDelays = [5000, 10000]
const onScroll = () => { const el = stream.value; if (el) following.value = el.scrollHeight - el.scrollTop - el.clientHeight < 48 }
const scrollToLatest = () => nextTick(() => { if (stream.value && following.value) stream.value.scrollTop = stream.value.scrollHeight })
const canAutoRefresh = () => !disposed && live.value && !loadError.value && page.value === 1 && !keyword.value && following.value && !drawerVisible.value
const markNewRecords = () => {
  hasNew.value = true
  // 请求的快照可能早于这次事件；响应回来后仍需补齐或保留提醒。
  if (request.pending) queuedRefresh = true
}
const viewIsCurrent = (group, filter) => group === groupId.value && filter === source.value
const cancelAuto = () => { if (timer) { clearTimeout(timer); timer = null } }
const cancelCount = () => {
  if (countTimer) { clearTimeout(countTimer); countTimer = null }
  countRequest.cancel()
}
const countKey = () => `${groupId.value}\u0000${source.value}\u0000${snapshot.value || ''}`
const scheduleCount = (delay = 0) => {
  if (countTimer) clearTimeout(countTimer)
  countTimer = null
  if (page.value !== 1 || keyword.value || !snapshot.value) return
  countFailed.value = false
  countTimer = setTimeout(loadCount, delay)
}
const loadCount = async () => {
  countTimer = null
  if (disposed || page.value !== 1 || keyword.value || !snapshot.value) return
  const key = countKey()
  // count 只在无关键词时执行，不传 q；countKey 也保持不含 q。
  const params = { groupId: groupId.value || undefined, source: source.value || undefined, snapshot: snapshot.value }
  try {
    await countRequest.run(signal => api.get('/chat/timeline/count', { params, signal, skipErrorMessage: true }), ({ data }) => {
      if (!disposed && page.value === 1 && key === countKey() && Number.isInteger(data.totalCount)) {
        applyTotal(data.totalCount, params.snapshot)
        countFailed.value = false
      }
    })
  } catch {
    // 总数只影响页脚；正文和“更早”入口继续可用。先按 5s/10s 退避自动重试，仍失败才显示“暂无法统计”。
    if (disposed || page.value !== 1 || key !== countKey()) return
    if (countRetries < countRetryDelays.length) {
      countTimer = setTimeout(loadCount, countRetryDelays[countRetries++])
      return
    }
    countFailed.value = true
  }
}
const mergeLiveMessage = (message, { scroll = true } = {}) => {
  const advanced = advanceMessageSnapshot(snapshot.value, message.id)
  if (!advanced) { signalNew(); return }
  const key = `message:${Number(message.id)}`
  const existed = items.value.some(entry => `${entry.kind}:${entry.id}` === key)
  const match = message.groupId && groups.value.find(group => group.groupOpenId === message.groupId)
  const groupName = match?.name || match?.qqName || null
  const fullBefore = items.value.length >= pageSize
  const merged = mergeTimelineMessage(items.value, message, { pageSize, groupName })
  if (!existed) {
    items.value = merged
    if (fullBefore) hasMore.value = true
    const beyondCounted = advanceMessageSnapshot(countedSnapshot, message.id)
    if (Number.isInteger(total.value) && beyondCounted && beyondCounted !== countedSnapshot
      && !countedLiveMessages.has(key)) {
      total.value += 1
      countedLiveMessages.add(key)
    }
    // 老消息不推进快照，也不能把正在统计同一快照的请求或重试不断推迟。
    if (advanced !== snapshot.value) { cancelCount(); scheduleCount(650) }
    if (scroll) scrollToLatest()
  }
  snapshot.value = advanced
}
const flushPendingMessages = () => {
  if (!pendingMessages.length) return
  const pending = pendingMessages
  pendingMessages = []
  if (!canAutoRefresh() || hasNew.value || queuedRefresh) { markNewRecords(); return }
  for (const message of pending) mergeLiveMessage(message, { scroll: false })
  if (following.value) scrollToLatest()
}
const finishLoad = () => {
  if (request.pending) return
  loading.value = false
  flushPendingMessages()
  if (queuedRefresh) {
    queuedRefresh = false
    if (canAutoRefresh()) scheduleAutoRefresh()
    else markNewRecords()
  }
}
const applyLatest = (data, group, filter, quiet) => {
  if (!viewIsCurrent(group, filter) || page.value !== 1 || keyword.value) return
  // 静默校准返回时用户可能已经开始阅读，不替换其正在看的内容。
  if (quiet && !canAutoRefresh()) { markNewRecords(); return }
  items.value = Array.isArray(data.items) ? data.items : []
  applyTotal(data.totalCount, data.snapshot || null)
  page.value = data.page || 1
  snapshot.value = data.snapshot || null
  hasMore.value = !!data.hasMore
  hasNew.value = false
  if (total.value === null) scheduleCount(300)
  scrollToLatest()
}
const loadLatest = async ({ quiet = false } = {}) => {
  if (!quiet) { loading.value = true; loadError.value = false }
  const group = groupId.value, filter = source.value
  const params = { pageSize, groupId: group || undefined, source: filter || undefined }
  try {
    await request.run(signal => api.get('/chat/timeline/latest', { params, signal, skipErrorMessage: true }),
      ({ data }) => applyLatest(data, group, filter, quiet))
  } catch {
    if (!disposed && viewIsCurrent(group, filter)) { if (quiet) hasNew.value = true; else loadError.value = true }
  } finally { finishLoad() }
}
const loadExact = async () => {
  loading.value = true; loadError.value = false
  const group = groupId.value, filter = source.value, query = keyword.value, wantedPage = page.value, wantedSnapshot = snapshot.value
  const params = { page: wantedPage, pageSize, groupId: group || undefined, source: filter || undefined, q: query || undefined, snapshot: wantedSnapshot || undefined }
  try {
    await request.run(signal => api.get('/chat/timeline', { params, signal, skipErrorMessage: true }), ({ data }) => {
      if (!viewIsCurrent(group, filter) || keyword.value !== query || page.value !== wantedPage) return
      items.value = Array.isArray(data.items) ? data.items : []
      // 精确端点在深分页等场景可能返回未知总数；null 不能当成 0。
      applyTotal(data.totalCount, data.snapshot || null)
      page.value = data.page || 1
      snapshot.value = data.snapshot || null
      hasMore.value = !!data.hasMore
      if (!wantedSnapshot) hasNew.value = false
      scrollToLatest()
    })
  } catch {
    if (!disposed && viewIsCurrent(group, filter) && keyword.value === query) loadError.value = true
  } finally { finishLoad() }
}
const loadCurrent = async ({ quiet = false } = {}) =>
  page.value === 1 && !keyword.value ? loadLatest({ quiet }) : loadExact()
const resetView = () => {
  cancelAuto(); cancelCount(); queuedRefresh = false; pendingMessages = []
  snapshot.value = null; page.value = 1; items.value = []; applyTotal(null, null); hasMore.value = false; countFailed.value = false; countRetries = 0
  following.value = true; hasNew.value = false; loadCurrent()
}
const refreshLatest = () => {
  cancelAuto(); cancelCount(); queuedRefresh = false; pendingMessages = []
  snapshot.value = null; page.value = 1; applyTotal(null, null); hasMore.value = false; countFailed.value = false; countRetries = 0
  following.value = true; hasNew.value = false; loadCurrent()
}
const selectGroup = value => { if (groupId.value !== value) { groupId.value = value; resetView() } }
const setSource = value => { if (source.value !== value) { source.value = value; resetView() } }
const applySearch = () => { keyword.value = searchInput.value.trim(); resetView() }
const clearSearch = () => { searchInput.value = ''; applySearch() }
const showAll = () => { source.value = ''; searchInput.value = ''; keyword.value = ''; resetView() }
const onPage = value => {
  // 在途的静默校准会被这次精确查询 abort，而 LatestRequest 对 abort 是静默 resolve；
  // 不先记下提醒，这次校准本应带回的 Bot/决策记录就会被静默丢弃。
  if (timer || queuedRefresh || pendingMessages.length || request.pending) markNewRecords()
  cancelAuto(); cancelCount(); queuedRefresh = false; pendingMessages = []
  page.value = value; following.value = true
  // 带着未读提醒回到第 1 页时改走最新页（不带快照），才能真正取回缺口里的记录；
  // 在第 2 页浏览期间仍走精确分页，不推进快照。
  if (value === 1 && hasNew.value && !keyword.value) { loadLatest(); return }
  loadExact()
}
const openDetails = entry => { selectedEntry.value = entry; drawerVisible.value = true }
const loadGroups = async () => {
  try { const { data } = await api.get('/groups', { signal: groupRequest.signal, skipErrorMessage: true }); groups.value = data || []; groupsError.value = false }
  catch { if (!disposed) groupsError.value = true }
}
const scheduleAutoRefresh = () => {
  if (!canAutoRefresh() || disposed) return
  if (request.pending) { queuedRefresh = true; return }
  if (timer) return
  timer = setTimeout(() => {
    timer = null
    if (disposed) return
    if (!canAutoRefresh()) { markNewRecords(); return }
    if (request.pending) { queuedRefresh = true; return }
    loadLatest({ quiet: true })
  }, 1500)
}
// Bot/决策推送失败只记 warning，普通消息会继续把快照推过缺口；
// 每 60 秒静默校准一次兜底补齐，不依赖单次推送成功。用递归 setTimeout 而非 setInterval。
const runCalibration = () => {
  calibrationTimer = null
  if (disposed) return
  if (canAutoRefresh() && !request.pending) loadLatest({ quiet: true })
  calibrationTimer = setTimeout(runCalibration, 60_000)
}
const cancelCalibration = () => { if (calibrationTimer) { clearTimeout(calibrationTimer); calibrationTimer = null } }
const signalNew = () => {
  if (disposed || !live.value) return
  if (!canAutoRefresh()) { markNewRecords(); return }
  if (request.pending) { queuedRefresh = true; return }
  scheduleAutoRefresh()
}
const handleReceiveMessage = message => {
  if (disposed || !live.value || source.value === 'decision' || !matchesChatMessage(message, { groupId: groupId.value, source: source.value })) return
  if (!canAutoRefresh()) { markNewRecords(); return }
  // 有跳过的记录或待校准的 Bot/重连事件时，单条推送不能证明新快照完整。
  if (hasNew.value || queuedRefresh || timer) { signalNew(); return }
  if (request.pending) {
    if (advanceMessageSnapshot(snapshot.value, message.id)) {
      pendingMessages.push(message)
      if (pendingMessages.length > 100) pendingMessages.shift()
    } else queuedRefresh = true
    return
  }
  mergeLiveMessage(message)
}
const connect = () => {
  if (unsubscribe || disposed) return
  unsubscribe = subscribeRealtime({
    ReceiveMessage: handleReceiveMessage,
    AiResponseCompleted: message => { if ((!groupId.value || message.groupId === groupId.value) && ['', 'bot', 'proactive'].includes(source.value)) signalNew() },
    ProactiveEvaluated: event => { if ((!groupId.value || event.groupId === groupId.value) && ['', 'decision', 'proactive'].includes(source.value)) signalNew() },
    Resync: signalNew
  })
}
const disconnect = () => {
  unsubscribe?.(); unsubscribe = null
  if (timer || queuedRefresh || pendingMessages.length) markNewRecords()
  cancelAuto(); queuedRefresh = false; pendingMessages = []
}
const toggleLive = on => {
  if (on) { connect(); signalNew() }
  else disconnect()
}
onMounted(async () => {
  connect()
  calibrationTimer = setTimeout(runCalibration, 60_000)
  await Promise.allSettled([loadCurrent(), loadGroups()])
})
onUnmounted(() => {
  disposed = true; disconnect(); cancelCount(); cancelCalibration()
  request.cancel(); groupRequest.abort()
})
</script>
<style scoped>
.chat-history-card :deep(.el-card__body) { padding: 0; }
.chat-workspace { display: grid; grid-template-columns: 200px minmax(0, 1fr); }
.chat-groups { min-width: 0; border-right: 1px solid var(--panel-border-soft); }
.groups-heading { display: flex; justify-content: space-between; align-items: center; padding: 19px 18px 14px; }
.groups-heading h2 { margin: 0; font-size: 14px; font-weight: 600; }
.groups-heading > span { color: var(--panel-text-muted); font-size: 12px; }
.group-search { width: calc(100% - 28px); margin: 0 14px 12px; }
.group-list { max-height: 560px; overflow-y: auto; scrollbar-width: thin; }
.group-button { display: flex; align-items: center; gap: 10px; width: calc(100% - 16px); padding: 12px 10px; margin: 0 8px 4px; border: 0; border-radius: 8px; background: transparent; text-align: left; font-family: inherit; color: var(--panel-text-regular); cursor: pointer; }
.group-button:hover { background: var(--panel-raised); }
.group-button[aria-pressed="true"] { background: var(--panel-accent-soft); }
.group-button > span:last-child { min-width: 0; }
.group-button b { display: block; font-size: 13px; font-weight: 500; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.group-button[aria-pressed="true"] b { color: var(--panel-accent-text); }
.group-button small { display: block; margin-top: 3px; font-size: 12px; color: var(--panel-text-muted); }
.group-avatar { display: grid; place-items: center; width: 29px; height: 32px; flex: none; border-radius: 8px; background: var(--panel-raised); color: var(--panel-text-muted); font-size: 12px; }
.all-groups > .el-icon { width: 29px; font-size: 18px; flex: none; color: var(--panel-accent-text); }
.group-note, .group-empty { margin: 20px 18px; font-size: 12px; color: var(--panel-text-muted); }
.group-empty p { margin: 0; }
.chat-conversation { min-width: 0; }
.conversation-heading { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 10px; padding: 20px 24px 16px; border-bottom: 1px solid var(--panel-border-soft); }
.conversation-heading h2 { margin: 0; font-size: 16px; font-weight: 600; overflow-wrap: anywhere; }
.conversation-heading p { margin: 4px 0 0; font-size: 12px; color: var(--panel-text-muted); }
.chat-toolbar { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 12px; padding: 14px 18px 10px; }
.source-filters { display: flex; flex-wrap: wrap; gap: 3px; }
.source-filters button { background: transparent; color: var(--panel-text-muted); border: 0; border-radius: 6px; padding: 6px 9px; font: inherit; font-size: 13px; cursor: pointer; }
.source-filters button:hover { background: var(--panel-raised); }
.source-filters button[aria-pressed="true"] { color: var(--panel-accent-text); background: var(--panel-accent-soft); font-weight: 500; }
.chat-live { display: flex; align-items: center; gap: 7px; color: var(--panel-text-muted); font-size: 12px; }
.chat-live .el-button { margin-left: 5px; }
.chat-search { display: flex; align-items: center; gap: 8px; padding: 0 24px 16px; }
.chat-search > .el-input { min-width: 0; }
.search-summary, .new-message-notice { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 8px; padding: 10px 24px; font-size: 13px; color: var(--panel-text-muted); border-top: 1px solid var(--panel-border-soft); }
.search-summary > span { overflow-wrap: anywhere; }
.new-message-notice { color: var(--panel-accent-text); background: var(--panel-accent-soft); }
.history-error { margin: 0 24px 12px; width: auto; }
.conversation-stream { min-height: 340px; max-height: min(720px, 65vh); overflow-y: auto; scrollbar-width: thin; padding: 0 24px 24px; overflow-anchor: none; }
.chat-day { display: flex; align-items: center; gap: 10px; margin: 14px 0 22px; color: var(--panel-text-muted); font-size: 12px; }
.chat-day::after { content: ''; flex: 1; height: 1px; background: var(--panel-border-soft); }
.chat-message { display: flex; align-items: flex-start; gap: 10px; margin-bottom: 24px; }
.chat-message:last-child { margin-bottom: 0; }
.sender-avatar { width: 30px; height: 30px; display: grid; place-items: center; flex: none; border-radius: 8px; background: var(--panel-raised); color: var(--panel-text-muted); font-size: 12px; }
.bot-avatar { background: var(--panel-accent-text); border-radius: 0; mask: url('/logo-mark.svg') center / contain no-repeat; }
.message-body { min-width: 0; flex: 1; }
.message-meta { display: flex; align-items: baseline; flex-wrap: wrap; gap: 6px 10px; margin-bottom: 6px; color: var(--panel-text-muted); font-size: 12px; }
.message-meta b { font-size: 13px; font-weight: 500; color: var(--panel-text-regular); overflow-wrap: anywhere; }
.message-meta time { font-variant-numeric: tabular-nums; }
.message-group { overflow-wrap: anywhere; }
.message-text { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; color: var(--panel-text); font-size: 14px; line-height: 1.85; }
.bot-message .message-text { background: var(--panel-accent-soft); border-radius: 2px 10px 10px 10px; padding: 11px 14px; }
.bot-message .message-source { color: var(--panel-accent-text); }
.message-bottom { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; margin-top: 7px; font-size: 12px; color: var(--panel-text-muted); }
.message-bottom > span { display: flex; align-items: center; gap: 4px; }
.message-bottom .el-button .el-icon { margin-left: 4px; }
.image-note { display: inline-block; margin-top: 4px; color: var(--panel-text-muted); font-size: 12px; }
.decision-event { display: flex; align-items: baseline; flex-wrap: wrap; gap: 7px 10px; padding-top: 13px; margin: 4px 0 24px 40px; border-top: 1px solid var(--panel-border-soft); color: var(--panel-text-muted); font-size: 12px; }
.decision-event > .el-icon { align-self: center; }
.decision-event time { font-variant-numeric: tabular-nums; }
.event-reason { overflow-wrap: anywhere; }
.event-group { overflow-wrap: anywhere; }
.conversation-footer { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 12px; padding: 13px 24px; border-top: 1px solid var(--panel-border-soft); }
.conversation-footer > div:first-child { display: flex; flex-wrap: wrap; gap: 8px 16px; color: var(--panel-text-muted); font-size: 12px; }
.chat-empty { min-height: 310px; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 12px; text-align: center; color: var(--panel-text-muted); }
.chat-empty h3 { margin: 0; font-size: 15px; font-weight: 500; color: var(--panel-text-regular); }
.chat-empty p { margin: 0; font-size: 13px; line-height: 1.8; }
.empty-brand { width: 38px; height: 30px; background: var(--panel-accent-text); mask: url('/logo-mark.svg') center / contain no-repeat; opacity: .65; }
.observe-help { max-width: 390px; }
.mobile-group-picker { display: none; }
.mobile-groups-error { display: none; }
html.compact .chat-message { margin-bottom: 18px; }
html.compact .conversation-heading { padding-top: 16px; padding-bottom: 13px; }
html.compact .decision-event { margin-bottom: 18px; }
@media (max-width: 1200px) { .chat-workspace { grid-template-columns: 180px minmax(0, 1fr); } .conversation-heading, .chat-search, .conversation-footer { padding-left: 18px; padding-right: 18px; } .conversation-stream { padding-left: 18px; padding-right: 18px; } }
@media (max-width: 700px) { .chat-workspace { display: block; } .chat-groups { display: none; } .mobile-group-picker { display: block; padding: 14px 16px 0; } .mobile-group-picker .el-select { width: 100%; } .mobile-groups-error { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 8px 16px 0; font-size: 12px; color: var(--panel-text-muted); } .conversation-heading { padding: 16px; } .chat-toolbar { padding: 12px 10px; gap: 8px; } .chat-search { padding: 0 16px 14px; } .conversation-stream { padding: 0 14px 20px; min-height: 300px; max-height: 65vh; } .sender-avatar { width: 26px; height: 26px; } .chat-message { gap: 8px; } .decision-event { margin-left: 34px; } .conversation-footer { padding: 12px 16px; } .search-summary, .new-message-notice { padding: 10px 16px; } .source-filters button { font-size: 12px; padding: 6px 8px; } }
@media (pointer: coarse) { .source-filters button, .group-button { min-height: 44px; } }
</style>
