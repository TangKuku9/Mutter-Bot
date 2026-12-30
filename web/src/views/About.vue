<template>
  <div class="about">
    <el-card shadow="never" class="hero-card">
      <div class="hero">
        <div class="hero-brand">
          <div>
            <div class="hero-title">
              <img :src="`/logo-lockup.svg?v=${version}`" alt="Mutter" class="hero-lockup brand-lockup-light" />
              <img :src="`/logo-lockup-dark.svg?v=${version}`" alt="Mutter" class="hero-lockup brand-lockup-dark" />
              <el-tag size="small" effect="plain" round>v{{ version }}</el-tag>
            </div>
            <div class="hero-sub">会看气氛的 QQ 群聊智能助手</div>
          </div>
        </div>
        <div class="hero-actions">
          <el-button type="primary" @click="openLink(repoUrl)">GitHub 仓库</el-button>
          <el-button @click="openLink(readmeUrl)">使用文档</el-button>
        </div>
      </div>
      <p class="hero-desc">
        基于 .NET 10 与 QQ 官方机器人 API 构建的群聊助手。支持 @ 回复、私聊与多模态图文理解，
        还能先观察群聊氛围，再决定要不要接话。
      </p>
      <div class="hero-tags">
        <span v-for="tag in heroTags" :key="tag" class="hero-tag"># {{ tag }}</span>
      </div>
    </el-card>

    <el-row :gutter="16">
      <el-col :xs="24" :lg="14">
        <el-card shadow="never" class="fill">
          <template #header>
            <div class="card-head">
              <b>运行状态</b>
              <el-button size="small" text @click="refreshBotStatus()">刷新</el-button>
            </div>
          </template>
          <el-descriptions :column="singleColumn ? 1 : 2" border>
            <el-descriptions-item label="管理面板">
              <el-tag :type="panelAvailability.type" size="small" effect="plain">{{ panelAvailability.text }}</el-tag>
            </el-descriptions-item>
            <el-descriptions-item label="机器人">
              <el-tag :type="botReadiness.type" size="small" effect="plain">{{ botReadiness.text }}</el-tag>
            </el-descriptions-item>
            <el-descriptions-item label="运行时长">{{ status.uptime || '-' }}</el-descriptions-item>
            <el-descriptions-item label="服务版本">{{ status.version || '-' }}</el-descriptions-item>
            <el-descriptions-item label="Bot QQ">{{ status.botQQ || '-' }}</el-descriptions-item>
            <el-descriptions-item label="昵称">{{ status.botNickname || '-' }}</el-descriptions-item>
            <el-descriptions-item label="面板端口">{{ status.webPanelPort || '-' }}</el-descriptions-item>
          </el-descriptions>

          <div class="quick-start">
            <div class="quick-steps">
              <div class="quick-title">快速上手</div>
              <div v-for="(step, index) in quickStart" :key="step" class="quick-step">
                <span class="quick-index">{{ index + 1 }}</span>
                <span>{{ step }}</span>
              </div>
            </div>
            <div class="update-check">
              <template v-if="updateState.type === 'install'">
                <el-tooltip
                  :content="`v${update.stagedVersion || update.latestVersion} 已下载，点击确认安装并重启`"
                  placement="top"
                >
                  <el-link type="success" class="update-action" @click="requestInstall">
                    {{ updateState.text }}
                    <el-icon><Download /></el-icon>
                  </el-link>
                </el-tooltip>
                <span v-if="update.applyError" class="update-feedback error">更新失败：{{ update.applyError }}</span>
              </template>
              <el-tooltip
                v-else-if="updateState.type === 'update'"
                :content="`将下载 v${update.latestVersion}，下载完成后可选择是否安装`"
                placement="top"
              >
                <el-link type="success" class="update-action" @click="downloadUpdate">
                  {{ updateState.text }}
                  <el-icon><Download /></el-icon>
                </el-link>
              </el-tooltip>
              <div v-else-if="updateState.type === 'downloading'" class="update-progress">
                <el-progress :percentage="update.progress" :stroke-width="6" :show-text="false" />
                <span class="update-feedback downloading">{{ updateState.text }}</span>
                <span v-if="downloadBytesText" class="update-feedback muted">{{ downloadBytesText }}</span>
                <span v-if="update.progressError" class="update-feedback error">{{ update.progressError }}</span>
              </div>
              <div v-else-if="updateState.type === 'resume'" class="update-progress">
                <el-progress :percentage="update.progress" :stroke-width="6" :show-text="false" />
                <el-tooltip content="已下载的部分会保留，从断点继续" placement="top">
                  <el-link type="success" class="update-action" @click="downloadUpdate">
                    {{ updateState.text }}
                    <el-icon><Download /></el-icon>
                  </el-link>
                </el-tooltip>
                <span v-if="downloadBytesText" class="update-feedback muted">已下载 {{ downloadBytesText }}</span>
                <span v-if="update.progressError" class="update-feedback error">{{ update.progressError }}</span>
              </div>
              <div v-else-if="updateState.type === 'retry'" class="update-progress">
                <el-link type="success" class="update-action" @click="downloadUpdate">
                  {{ updateState.text }}
                  <el-icon><Download /></el-icon>
                </el-link>
                <span v-if="update.progressError" class="update-feedback error">{{ update.progressError }}</span>
              </div>
              <el-tooltip
                v-else-if="updateState.type === 'manual'"
                :content="update.selfUpdateReason || '当前环境请前往 GitHub 手动更新'"
                placement="top"
              >
                <el-link type="warning" class="update-action" @click="openLatestRelease">
                  {{ updateState.text }}
                  <el-icon><ArrowRight /></el-icon>
                </el-link>
              </el-tooltip>
              <span v-else class="update-feedback" :class="updateState.type">{{ updateState.text }}</span>
              <span v-if="activeMirror" class="update-feedback muted">镜像 · {{ activeMirror }}</span>
              <span v-if="updatePlanText && !update.downloading" class="update-feedback muted">{{ updatePlanText }}</span>
              <el-button
                :loading="update.checking"
                :disabled="update.downloading || update.installing || update.restarting"
                @click="checkUpdate"
              >
                检查更新
              </el-button>
              <el-button
                size="small"
                text
                :disabled="update.downloading || update.installing || update.restarting"
                @click="openUpdateSettings"
              >
                更新设置
              </el-button>
            </div>
          </div>
        </el-card>
      </el-col>

      <el-col :xs="24" :lg="10">
        <el-card shadow="never" class="fill">
          <template #header><b>面板设置</b></template>

          <div class="setting-row setting-row-theme">
            <div class="setting-main">
              <div class="setting-name">主题色</div>
              <div class="setting-desc">按钮、链接与选中态</div>
            </div>
            <div class="color-options">
              <button
                v-for="color in colorPresets"
                :key="color.value"
                type="button"
                class="color-dot"
                :class="{ active: isActiveColor(color.value) }"
                :aria-pressed="isActiveColor(color.value)"
                :style="{ backgroundColor: color.value }"
                :title="color.name"
                :aria-label="`主题色：${color.name}`"
                @click="panelSettings.primaryColor = color.value"
              >
                <el-icon v-if="isActiveColor(color.value)"><Check /></el-icon>
              </button>
            </div>
          </div>

          <div class="setting-row">
            <div class="setting-main"><div class="setting-name">自定义颜色</div><div class="setting-desc">文字对比度自动适配</div></div>
            <label class="custom-color-control"><span>{{ panelSettings.primaryColor.toUpperCase() }}</span><input v-model="panelSettings.primaryColor" type="color" aria-label="自定义主题色" /></label>
          </div>

          <div class="setting-row">
            <div class="setting-main">
              <div class="setting-name">深色模式</div>
              <div class="setting-desc">切换面板明暗配色</div>
            </div>
            <el-switch v-model="panelSettings.darkMode" aria-label="深色模式" />
          </div>

          <div class="setting-row">
            <div class="setting-main">
              <div class="setting-name">紧凑模式</div>
              <div class="setting-desc">缩小菜单与卡片间距</div>
            </div>
            <el-switch v-model="panelSettings.compact" aria-label="紧凑模式" />
          </div>

          <div class="setting-preview">
            <span class="setting-desc">效果预览</span>
            <el-button type="primary" size="small">主按钮</el-button>
            <el-tag size="small">标签</el-tag>
            <el-link type="primary" underline="never">链接</el-link>
          </div>

          <div class="setting-foot">
            <span class="setting-desc">设置保存在当前浏览器</span>
            <el-button size="small" text @click="resetPanelSettings">恢复默认</el-button>
          </div>
        </el-card>
      </el-col>
    </el-row>

    <el-card shadow="never">
      <template #header><b>核心能力</b></template>
      <div class="feature-grid">
        <div v-for="feature in features" :key="feature.title" class="feature">
          <el-icon class="feature-icon"><component :is="feature.icon" /></el-icon>
          <div>
            <div class="feature-title">{{ feature.title }}</div>
            <div class="feature-desc">{{ feature.desc }}</div>
          </div>
        </div>
      </div>
    </el-card>

    <el-card shadow="never">
      <template #header><b>项目与协议</b></template>
      <div class="footer-grid">
        <div class="footer-item">
          <div class="footer-label">源码仓库</div>
          <el-link type="primary" :href="repoUrl" target="_blank" rel="noopener">
            {{ repoUrl.replace('https://', '') }}
          </el-link>
        </div>
        <div class="footer-item">
          <div class="footer-label">开源协议</div>
          <el-link type="primary" :href="licenseUrl" target="_blank" rel="noopener">MIT License</el-link>
        </div>
        <div class="footer-item">
          <div class="footer-label">反馈问题</div>
          <el-link type="primary" :href="issuesUrl" target="_blank" rel="noopener">GitHub Issues</el-link>
        </div>
      </div>

      <div class="stack-block">
        <div class="footer-label">技术栈</div>
        <div class="stack-grid">
          <div v-for="item in stack" :key="item.name" class="stack-cell">
            <span class="stack-name">{{ item.name }}</span>
            <span class="stack-desc">{{ item.desc }}</span>
          </div>
        </div>
      </div>

      <el-alert class="disclaimer" type="info" :closable="false" show-icon
        title="本项目仅供学习交流与个人研究使用，运行与二次开发请遵守 QQ 机器人平台规则与相关法律法规。" />
    </el-card>
  </div>

  <el-dialog v-model="updateSettingsVisible" title="更新设置" width="660px" @closed="resetSettingsFeedback">
    <el-form label-width="96px" :disabled="!settingsLoaded || settingsSaving || settingsTesting">
      <el-form-item label="更新方式">
        <el-radio-group v-model="updateSettings.mode">
          <el-radio-button value="auto">自动</el-radio-button>
          <el-radio-button value="full">仅完整包</el-radio-button>
          <el-radio-button value="check">仅检查</el-radio-button>
        </el-radio-group>
        <div class="hint">
          “自动”会优先下载兼容的应用层包，否则使用完整包。安装前仍需确认。
        </div>
      </el-form-item>

      <el-form-item label="更新源">
        <el-radio-group v-model="updateSettings.source">
          <el-radio-button value="github">GitHub 优先</el-radio-button>
          <el-radio-button value="mirror">指定镜像</el-radio-button>
          <el-radio-button value="custom">自定义</el-radio-button>
        </el-radio-group>
        <div v-if="updateSettings.source === 'github'" class="hint">
          优先直连 GitHub，连接失败时自动尝试第三方镜像。已内置更新地址和验签公钥，无需配置。
        </div>
      </el-form-item>

      <el-form-item v-if="updateSettings.source !== 'github'" label="清单地址">
        <el-input
          v-model="updateSettings.manifestUrl"
          placeholder="https://example.com/mutter-bot/update.json"
        />
      </el-form-item>

      <el-form-item v-if="updateSettings.source !== 'github'" label="签名公钥">
        <el-input
          v-model="updateSettings.publicKey"
          type="textarea"
          :rows="3"
          placeholder="请输入 PEM 或 Base64 SPKI 格式的公钥"
        />
        <div class="hint">
          镜像和自定义源必须验证更新清单的签名。请填写发布方的公钥，切勿填写私钥。
        </div>
      </el-form-item>

      <el-form-item>
        <el-button :loading="settingsTesting" @click="testUpdateSource">测试更新源</el-button>
        <el-button type="primary" :loading="settingsSaving" @click="saveUpdateSettings">保存</el-button>
      </el-form-item>
    </el-form>

    <el-alert v-if="settingsError" type="error" :closable="false" show-icon :title="settingsError"
      style="margin-bottom: 12px" />

    <div v-if="settingsTestResult" class="settings-test">
      <el-tag :type="settingsTestResult.reachable ? 'success' : 'danger'" size="small" effect="plain">
        {{ settingsTestResult.reachable ? '源可用' : '源不可用' }}
      </el-tag>
      <span v-if="settingsTestResult.version">版本 {{ settingsTestResult.version }}</span>
      <span v-if="settingsTestResult.mirrorHost">镜像 · {{ settingsTestResult.mirrorHost }}</span>
      <span>{{ settingsTestResult.latencyMs }} ms</span>
      <span>签名：{{ signatureLabel(settingsTestResult.signatureStatus) }}</span>
      <span v-if="settingsTestResult.reachable">
        完整包 {{ formatBytes(settingsTestResult.fullAssetSize) }}
        <template v-if="settingsTestResult.appAssetSize">
          / 应用层 {{ formatBytes(settingsTestResult.appAssetSize) }}
        </template>
      </span>
      <div v-if="settingsTestResult.error" class="settings-test-error">
        {{ settingsTestResult.error }}
      </div>
    </div>

    <div class="probe-footnote">
      更新设置保存在安装目录的 <code>update-settings.json</code>，更新时不会被覆盖。
    </div>
  </el-dialog>
</template>

<script setup>
import { computed, ref, watch, onMounted, onUnmounted } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowRight, ChatDotRound, Download, Opportunity, Picture, User, Search, Monitor, Check } from '@element-plus/icons-vue'
import { appVersion as version } from '../version'
import { panelSettings, colorPresets, resetPanelSettings } from '../panelSettings'
import api from '../api'
import { botReadiness, botStatus, panelAvailability, refreshBotStatus } from '../botStatus'
import { useMediaQuery } from '../useMediaQuery'

const singleColumn = useMediaQuery('(max-width: 600px)')

const repoUrl = 'https://github.com/TangKuku9/Mutter-Bot'
const readmeUrl = `${repoUrl}/blob/main/README.md`
const licenseUrl = `${repoUrl}/blob/main/LICENSE`
const issuesUrl = `${repoUrl}/issues`

const heroTags = ['群聊智能回复', '择机主动发言', '多模态识图', '群级人设', '联网搜索', '实时面板']

const quickStart = [
  '在「AI 设置」选择服务商预设，填写 API Key 与模型名。',
  '在「群管理」为需要互动的群指定人设与群专属提示词。',
  '按需打开「择机发言」，调整触发频率与静默时段。'
]

const stack = [
  { name: '.NET 10', desc: '宿主与 ASP.NET Core API' },
  { name: 'Vue 3', desc: '管理面板前端框架' },
  { name: 'Element Plus', desc: '面板组件库' },
  { name: 'Vite 6', desc: '前端构建与开发服务' },
  { name: 'SQLite + EF Core', desc: '本机数据持久化' },
  { name: 'SignalR', desc: '面板实时消息推送' },
  { name: 'QQ 官方机器人 API', desc: 'WebSocket 网关接入' }
]

const features = [
  { icon: ChatDotRound, title: '群聊智能回复', desc: '被 @ 时结合上下文、人设与附图生成回复。' },
  { icon: Opportunity, title: '择机主动发言', desc: '观察群聊氛围，判断话题是否值得接话。' },
  { icon: Picture, title: '多模态识图', desc: '自动解析群消息图片，交给视觉模型理解。' },
  { icon: User, title: '群级人设', desc: '为单个群指定专属人设与提示词，互不干扰。' },
  { icon: Search, title: '联网搜索', desc: '需要时先检索再回答，并可探测实际可用通道。' },
  { icon: Monitor, title: '实时管理面板', desc: '消息、日志、群配置与运行状态一屏掌握。' }
]

const isActiveColor = (value) => panelSettings.primaryColor.toLowerCase() === value.toLowerCase()

const status = computed(() => botStatus.data)

const openLink = (url) => window.open(url, '_blank', 'noopener,noreferrer')

const update = ref({
  checking: true,
  downloading: false,
  installing: false,
  restarting: false,
  staged: false,
  stagedVersion: '',
  progress: 0,
  progressPhase: '',
  downloadedBytes: 0,
  totalBytes: 0,
  resumable: false,
  progressError: '',
  currentVersion: '',
  latestVersion: '',
  hasUpdate: false,
  canSelfUpdate: false,
  selfUpdateReason: '',
  assetKind: 'full',
  assetSize: 0,
  appAssetSize: 0,
  fullAssetSize: 0,
  recommendedKind: 'full',
  runtimeChanged: false,
  source: 'github',
  signatureStatus: '',
  mirrorHost: '',
  downloadMirrorHost: '',
  stagedKind: '',
  releaseUrl: '',
  error: '',
  applyError: ''
})
const updateSettingsVisible = ref(false)
const settingsSaving = ref(false)
const settingsTesting = ref(false)
const settingsLoaded = ref(false)
const settingsError = ref('')
const settingsTestResult = ref(null)
const updateSettings = ref({
  mode: 'auto',
  source: 'github',
  manifestUrl: '',
  publicKey: ''
})
const settingsPayload = computed(() => {
  const { mode, source, manifestUrl, publicKey } = updateSettings.value
  return source === 'github' ? { mode, source } : { mode, source, manifestUrl, publicKey }
})
watch(settingsPayload, () => {
  settingsTestResult.value = null
  settingsError.value = ''
})
let updateTimer = null
let progressTimer = null
let progressTickBusy = false

const formatBytes = (bytes) => {
  const value = Math.max(0, Number(bytes) || 0)
  if (value >= 1024 * 1024 * 1024) return `${(value / 1024 / 1024 / 1024).toFixed(2)} GB`
  if (value >= 1024 * 1024) return `${(value / 1024 / 1024).toFixed(1)} MB`
  if (value >= 1024) return `${Math.round(value / 1024)} KB`
  return `${value} B`
}

const downloadBytesText = computed(() => {
  const downloaded = update.value.downloadedBytes
  const total = update.value.totalBytes
  if (!downloaded && !total) return ''
  return total > 0 ? `${formatBytes(downloaded)} / ${formatBytes(total)}` : formatBytes(downloaded)
})

const activeMirror = computed(() => {
  const state = update.value
  if (state.downloading || state.staged || state.resumable) return state.downloadMirrorHost
  return state.checking || state.error ? '' : state.mirrorHost
})

const updatePlanText = computed(() => {
  if (update.value.staged) {
    const kind = update.value.stagedKind === 'app' ? '应用层' : '完整包'
    return `已下载 v${update.value.stagedVersion || update.value.latestVersion} · ${kind}`
  }
  if (!update.value.hasUpdate || !update.value.canSelfUpdate || !update.value.assetSize) return ''
  const size = formatBytes(update.value.assetSize)
  if (update.value.assetKind === 'app') return `应用层更新 · ${size}（运行时无需重下）`
  if (update.value.runtimeChanged) return `完整包更新 · ${size}（运行时版本变化）`
  return `完整包更新 · ${size}`
})

const signatureLabel = (status) => ({
  valid: '有效',
  missing: '未签名',
  invalid: '无效',
  not_configured: '未配置公钥',
  legacy: '旧版 API'
}[status] || status || '未知')

const updateState = computed(() => {
  if (update.value.restarting) return { type: 'restarting', text: '更新完成，服务正在重启…' }
  if (update.value.installing) return { type: 'installing', text: '正在安装，服务即将重启…' }
  if (update.value.downloading) {
    let text
    if (update.value.progressPhase === 'extracting') text = '正在解压更新包…'
    else if (update.value.progressPhase === 'verifying') text = '正在校验更新包…'
    else if (update.value.progressPhase === 'retrying') text = `网络中断，正在重试下载… ${update.value.progress}%`
    else text = `正在下载更新… ${update.value.progress}%`
    return { type: 'downloading', text }
  }
  if (update.value.checking) return { type: 'checking', text: '正在检查…' }
  if (update.value.staged) return { type: 'install', text: '立即安装' }
  if (update.value.resumable) return { type: 'resume', text: '继续下载' }
  if (update.value.progressError) return { type: 'retry', text: '重新下载' }
  if (update.value.applyError) return { type: 'error', text: `更新失败：${update.value.applyError}` }
  if (update.value.error) return { type: 'error', text: `检查失败：${update.value.error}` }
  if (update.value.hasUpdate) {
    return update.value.canSelfUpdate
      ? { type: 'update', text: '立即更新' }
      : { type: 'manual', text: '手动更新' }
  }
  return { type: 'latest', text: '已是最新' }
})

const applyProgress = (data) => {
  const phase = String(data?.phase || 'idle')
  const active = Boolean(data?.active)
  const percent = Math.max(0, Math.min(100, Math.round(Number(data?.percent) || 0)))
  const downloadedBytes = Math.max(0, Number(data?.downloadedBytes) || 0)
  const totalBytes = Math.max(0, Number(data?.totalBytes) || 0)
  const downloadMirrorHost = data?.mirrorHost || ''

  if (active && ['downloading', 'retrying', 'verifying', 'extracting'].includes(phase)) {
    update.value = {
      ...update.value,
      checking: false,
      downloading: true,
      downloadMirrorHost,
      installing: false,
      staged: false,
      progress: percent,
      progressPhase: phase,
      downloadedBytes,
      totalBytes,
      resumable: false,
      progressError: ''
    }
    startProgressPolling()
    return 'active'
  }

  if (phase === 'done' || data?.staged) {
    const completed = update.value.downloading
    stopProgressPolling()
    update.value = {
      ...update.value,
      checking: false,
      downloading: false,
      staged: true,
      downloadMirrorHost,
      stagedVersion: data?.version || update.value.stagedVersion,
      stagedKind: data?.kind || update.value.stagedKind,
      progress: 100,
      progressPhase: 'done',
      downloadedBytes: totalBytes || downloadedBytes,
      totalBytes,
      resumable: false,
      progressError: ''
    }
    return completed ? 'completed' : 'staged'
  }

  if (phase === 'paused' || (phase === 'error' && data?.resumable)) {
    stopProgressPolling()
    update.value = {
      ...update.value,
      checking: false,
      downloading: false,
      staged: false,
      progress: percent,
      progressPhase: phase,
      downloadedBytes,
      totalBytes,
      resumable: Boolean(data?.resumable),
      downloadMirrorHost,
      progressError: data?.error || ''
    }
    return 'paused'
  }

  if (phase === 'error') {
    stopProgressPolling()
    update.value = {
      ...update.value,
      checking: false,
      downloading: false,
      staged: false,
      progress: percent,
      progressPhase: 'error',
      downloadedBytes,
      totalBytes,
      resumable: false,
      progressError: data?.error || '下载失败，请重试'
    }
    return 'error'
  }

  if (update.value.downloading) {
    stopProgressPolling()
    update.value = { ...update.value, downloading: false, progressPhase: 'idle' }
  }
  return 'idle'
}

const fetchProgress = async () => {
  const { data } = await api.get('/update/progress', { timeout: 5000, skipErrorMessage: true })
  return data
}

const hydrateProgress = async () => {
  try {
    return applyProgress(await fetchProgress())
  } catch {
    return 'unknown'
  }
}

const checkUpdate = async () => {
  if (update.value.downloading || update.value.installing || update.value.restarting) return
  update.value = { ...update.value, checking: true, error: '', applyError: '' }
  const startedAt = Date.now()
  let patch
  let checked = false
  try {
    // 最多三条线路各 7 秒，另留 GitHub 旧版 API 与请求开销。
    const { data } = await api.get('/update', { timeout: 30000, skipErrorMessage: true })
    checked = true
    patch = {
      currentVersion: data.currentVersion || '',
      latestVersion: data.latestVersion || '',
      hasUpdate: Boolean(data.hasUpdate),
      canSelfUpdate: Boolean(data.canSelfUpdate),
      selfUpdateReason: data.selfUpdateReason || '',
      assetKind: data.assetKind || 'full',
      assetSize: Number(data.assetSize) || 0,
      appAssetSize: Number(data.appAssetSize) || 0,
      fullAssetSize: Number(data.fullAssetSize) || 0,
      recommendedKind: data.recommendedKind || 'full',
      runtimeChanged: Boolean(data.runtimeChanged),
      source: data.source || 'github',
      mirrorHost: data.mirrorHost || '',
      signatureStatus: data.signatureStatus || '',
      staged: Boolean(data.staged),
      stagedVersion: data.stagedVersion || '',
      stagedKind: data.stagedKind || '',
      releaseUrl: data.releaseUrl || `${repoUrl}/releases/latest`,
      error: data.error || ''
    }
  } catch (err) {
    patch = {
      error: err?.response?.data?.error || '无法检查更新，请稍后重试'
    }
  }
  // 后端有 10 分钟缓存，检查常常瞬间返回；保留最短可见时长，让“正在检查…”能被看到。
  const remaining = 1000 - (Date.now() - startedAt)
  if (remaining > 0) await new Promise((resolve) => setTimeout(resolve, remaining))

  if (checked && !patch.hasUpdate && !patch.staged) {
    patch.resumable = false
    patch.progressError = ''
    patch.progressPhase = ''
    patch.progress = 0
    patch.downloadedBytes = 0
    patch.totalBytes = 0
  }
  update.value = { ...update.value, checking: false, ...patch }
  // 检查结果不能覆盖仍在进行中的下载：以服务端持久状态为准恢复进度。
  await hydrateProgress()
}

const openLatestRelease = () => {
  openLink(update.value.releaseUrl || `${repoUrl}/releases/latest`)
}

const waitForRestart = async () => {
  for (let i = 0; i < 90; i++) {
    await new Promise((resolve) => setTimeout(resolve, 2000))
    try {
      const { data } = await api.get('/auth/status', { timeout: 3000, skipErrorMessage: true })
      // 会话在内存中，重启后必然失效；仍为已登录说明旧进程还没退出，继续等。
      if (data?.authenticated) continue
      location.href = `/login.html?return=${encodeURIComponent('/#/about')}`
      return
    } catch {
      // 服务正在重启，继续等待
    }
  }
  update.value = { ...update.value, restarting: false, applyError: '服务重启超时，请手动刷新页面' }
}

const installUpdate = async () => {
  if (update.value.installing || update.value.restarting) return
  update.value = { ...update.value, installing: true, applyError: '' }
  try {
    const { data } = await api.post('/update/install', null, {
      timeout: 60000,
      skipErrorMessage: true
    })
    update.value = {
      ...update.value,
      installing: false,
      restarting: true,
      staged: false,
      latestVersion: data.version || update.value.latestVersion
    }
    waitForRestart()
  } catch (err) {
    update.value = {
      ...update.value,
      installing: false,
      applyError: err?.response?.data?.error || '请稍后重试'
    }
  }
}

const requestInstall = async () => {
  if (update.value.downloading || update.value.installing || update.value.restarting) return
  if (!update.value.staged) {
    await downloadUpdate()
    return
  }
  const version = update.value.stagedVersion || update.value.latestVersion
  try {
    await ElMessageBox.confirm(
      `Mutter v${version} 已下载并通过校验，是否立即安装并重启服务？重启期间面板会短暂不可用，完成后需要重新登录。`,
      '更新已就绪',
      {
        confirmButtonText: '立即安装并重启',
        cancelButtonText: '稍后',
        type: 'warning'
      }
    )
  } catch {
    // 用户选择稍后，保留“立即安装”入口
    return
  }
  await installUpdate()
}

const stopProgressPolling = () => {
  if (progressTimer) {
    clearInterval(progressTimer)
    progressTimer = null
  }
}

let progressFailures = 0

const startProgressPolling = () => {
  if (progressTimer) return
  progressFailures = 0
  progressTimer = setInterval(async () => {
    if (progressTickBusy) return
    progressTickBusy = true
    try {
      const data = await fetchProgress()
      progressFailures = 0
      const result = applyProgress(data)
      if (result === 'completed') await requestInstall()
    } catch {
      progressFailures += 1
      if (progressFailures >= 5 && update.value.downloading && !update.value.progressError) {
        update.value = {
          ...update.value,
          progressError: '暂时无法获取下载进度，连接恢复后会自动继续'
        }
      }
    } finally {
      progressTickBusy = false
    }
  }, 400)
}

const downloadUpdate = async () => {
  if (update.value.downloading || update.value.installing || update.value.restarting) return
  if (update.value.staged) {
    await requestInstall()
    return
  }
  if (!update.value.hasUpdate && !update.value.resumable && !update.value.progressError) return
  update.value = {
    ...update.value,
    downloading: true,
    progress: update.value.resumable ? update.value.progress : 0,
    progressPhase: 'downloading',
    resumable: false,
    progressError: '',
    error: '',
    applyError: ''
  }
  startProgressPolling()
  try {
    // 后端只负责启动后台任务并立即返回；下载进度由轮询独立获取，不再绑定这个请求。
    const { data } = await api.post('/update/stage', null, {
      timeout: 30000,
      skipErrorMessage: true
    })
    if (data?.staged) {
      stopProgressPolling()
      update.value = {
        ...update.value,
        downloading: false,
        progress: 100,
        progressPhase: 'done',
        staged: true,
        stagedVersion: data.version || update.value.latestVersion,
        stagedKind: data.kind || update.value.assetKind
      }
      await requestInstall()
    }
  } catch (err) {
    // 请求超时或网络错误时，后台任务可能已经启动；先核对服务端状态再决定是否报错。
    let progress = null
    try {
      progress = await fetchProgress()
    } catch {
      // 服务不可达时按启动失败处理
    }
    if (progress?.active) {
      applyProgress(progress)
      return
    }

    stopProgressPolling()
    update.value = {
      ...update.value,
      downloading: false,
      resumable: Boolean(progress?.resumable),
      progressPhase: progress?.phase || 'error',
      progressError:
        err?.response?.data?.error ||
        progress?.error ||
        '启动下载失败，请稍后重试'
    }
  }
}

const openUpdateSettings = async () => {
  updateSettingsVisible.value = true
  settingsLoaded.value = false
  settingsError.value = ''
  settingsTestResult.value = null
  try {
    const { data } = await api.get('/update/settings', { timeout: 5000, skipErrorMessage: true })
    updateSettings.value = { ...updateSettings.value, ...data }
    settingsLoaded.value = true
  } catch (err) {
    settingsError.value = err?.response?.data?.error || '读取更新设置失败'
  }
}

const resetSettingsFeedback = () => {
  settingsError.value = ''
  settingsTestResult.value = null
  settingsLoaded.value = false
}

const testUpdateSource = async () => {
  if (!settingsLoaded.value) return
  settingsTesting.value = true
  settingsError.value = ''
  settingsTestResult.value = null
  try {
    const { data } = await api.post('/update/test-source', settingsPayload.value, {
      timeout: 30000,
      skipErrorMessage: true
    })
    settingsTestResult.value = data
  } catch (err) {
    settingsError.value = err?.response?.data?.error || '测试更新源失败'
  } finally {
    settingsTesting.value = false
  }
}

const saveUpdateSettings = async () => {
  if (!settingsLoaded.value) return
  settingsSaving.value = true
  settingsError.value = ''
  try {
    await api.put('/update/settings', settingsPayload.value, {
      timeout: 10000,
      skipErrorMessage: true
    })
    ElMessage.success('更新设置已保存')
    updateSettingsVisible.value = false
    await checkUpdate()
  } catch (err) {
    settingsError.value = err?.response?.data?.error || '保存更新设置失败'
  } finally {
    settingsSaving.value = false
  }
}

onMounted(() => {
  hydrateProgress()
  checkUpdate()
  updateTimer = setInterval(checkUpdate, 30 * 60 * 1000)
})
onUnmounted(() => {
  clearInterval(updateTimer)
  stopProgressPolling()
})
</script>

<style scoped>
.about { display: flex; flex-direction: column; gap: 16px; }
.hero-card {
  background: linear-gradient(115deg, var(--panel-accent-soft), var(--panel-surface) 75%);
}
.hero { display: flex; justify-content: space-between; align-items: center; gap: 16px; flex-wrap: wrap; }
.hero-brand { display: flex; align-items: center; gap: 14px; }
.hero-lockup { width: 192px; height: 48px; }
.hero-title { display: flex; align-items: center; gap: 8px; font-size: 24px; font-weight: 700; color: var(--el-text-color-primary); }
.hero-sub { margin-top: 4px; font-size: 13px; color: var(--el-text-color-regular); }
.hero-actions { display: flex; gap: 8px; }
.hero-desc { margin: 16px 0 12px; font-size: 13px; line-height: 1.8; color: var(--el-text-color-regular); }
.hero-tags { display: flex; flex-wrap: wrap; gap: 8px; }
.hero-tag {
  padding: 4px 10px; border-radius: 999px; font-size: 12px;
  color: var(--panel-accent-text); background: var(--panel-accent-soft);
}
.card-head { display: flex; justify-content: space-between; align-items: center; }
.fill { height: 100%; }
.muted { color: var(--el-text-color-secondary); }
.quick-start {
  display: flex; flex-wrap: wrap; justify-content: space-between; align-items: flex-end;
  gap: 16px 24px; margin-top: 18px; padding-top: 14px;
  border-top: 1px dashed var(--el-border-color-lighter);
}
.quick-steps { flex: 1 1 320px; min-width: 0; }
.quick-title { margin-bottom: 10px; font-size: 13px; font-weight: 600; color: var(--el-text-color-primary); }
.quick-step { display: flex; gap: 10px; margin-bottom: 8px; font-size: 13px; line-height: 1.6; color: var(--el-text-color-regular); }
.quick-step:last-child { margin-bottom: 0; }
.quick-index {
  flex: 0 0 20px; height: 20px; border-radius: 50%; line-height: 20px; text-align: center;
  font-size: 12px; color: var(--panel-accent-text); background: var(--panel-accent-soft);
}
.update-check {
  display: flex; flex-direction: column; align-items: flex-end; gap: 8px;
  flex: 0 0 auto; margin-left: auto;
}
.update-feedback { font-size: 12px; line-height: 1.5; max-width: 280px; text-align: right; }
.update-feedback.checking, .update-feedback.latest { color: var(--el-text-color-secondary); }
.update-feedback.downloading, .update-feedback.installing, .update-feedback.restarting { color: var(--panel-accent-text); }
.update-feedback.error { color: var(--el-color-danger); }
.update-action { font-size: 13px; font-weight: 600; }
.update-action .el-icon { margin-left: 2px; }
.update-progress { display: flex; flex-direction: column; align-items: flex-end; gap: 4px; width: 200px; }
.update-progress .el-progress { width: 100%; }
.setting-row {
  display: flex; justify-content: space-between; align-items: center; gap: 12px;
  padding: 12px 0; border-bottom: 1px dashed var(--el-border-color-lighter);
}
.setting-row:first-child { padding-top: 2px; }
.setting-name { font-size: 13px; font-weight: 600; color: var(--el-text-color-primary); }
.setting-desc { margin-top: 2px; font-size: 12px; color: var(--el-text-color-secondary); }
.setting-row-theme { flex-wrap: wrap; row-gap: 14px; }
.color-options { display: flex; flex-wrap: nowrap; flex: 0 0 auto; justify-content: flex-end; gap: 10px; max-width: 100%; }
.color-dot {
  flex: 0 0 26px; width: 26px; height: 26px; padding: 0; border: 2px solid transparent; border-radius: 50%;
  display: inline-flex; align-items: center; justify-content: center; cursor: pointer;
  color: var(--panel-on-primary); transition: transform 0.15s, box-shadow 0.15s;
}
.color-dot:hover { transform: scale(1.1); }
.color-dot.active {
  box-shadow: 0 0 0 2px var(--panel-surface), 0 0 0 4px var(--panel-accent-text);
}
.color-dot .el-icon { font-size: 13px; }
.custom-color-control { display: flex; align-items: center; gap: 10px; color: var(--panel-text-muted); font-size: 12px; }
.custom-color-control input { width: 36px; height: 32px; padding: 3px; border: 1px solid var(--panel-border); border-radius: 6px; background: var(--panel-surface); cursor: pointer; }
.setting-preview {
  display: flex; flex-wrap: wrap; align-items: center; gap: 10px; margin-top: 14px;
  padding: 10px 12px; border-radius: 8px; background: var(--el-fill-color-light);
}
.setting-preview .setting-desc { margin-top: 0; margin-right: auto; }
.setting-foot {
  display: flex; justify-content: space-between; align-items: center;
  margin-top: 12px; padding-top: 12px; border-top: 1px dashed var(--el-border-color-lighter);
}
.feature-grid { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 12px; }
.feature {
  display: flex; gap: 12px; padding: 14px; border-radius: 8px;
  background: var(--el-fill-color-lighter); border: 1px solid var(--el-border-color-lighter);
}
.feature-icon { margin-top: 2px; font-size: 22px; color: var(--panel-accent-text); }
.feature-title { font-size: 14px; font-weight: 600; color: var(--el-text-color-primary); }
.feature-desc { margin-top: 4px; font-size: 12px; line-height: 1.6; color: var(--el-text-color-secondary); }
.footer-grid { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 12px; }
.footer-item { padding: 12px; border-radius: 8px; background: var(--el-fill-color-light); }
.footer-label { margin-bottom: 6px; font-size: 12px; color: var(--el-text-color-secondary); }
.stack-block { margin-top: 16px; padding-top: 14px; border-top: 1px dashed var(--el-border-color-lighter); }
.stack-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px 24px; }
.stack-cell { display: flex; justify-content: space-between; gap: 12px; font-size: 13px; }
.stack-name { font-weight: 600; color: var(--el-text-color-primary); white-space: nowrap; }
.stack-desc { color: var(--el-text-color-secondary); text-align: right; }
.disclaimer { margin-top: 16px; }
.hint { width: 100%; color: var(--el-text-color-secondary); font-size: 12px; line-height: 1.6; margin-top: 4px; }
.settings-test {
  display: flex; flex-wrap: wrap; align-items: center; gap: 8px 14px;
  padding: 10px 12px; border: 1px solid var(--el-border-color-lighter); border-radius: 8px;
  font-size: 12px; color: var(--el-text-color-regular);
}
.settings-test-error { flex-basis: 100%; color: var(--el-color-danger); line-height: 1.6; }
.probe-footnote { margin-top: 12px; color: var(--el-text-color-secondary); font-size: 12px; line-height: 1.7; }
@media (max-width: 1100px) {
  .feature-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
}
.about > .el-row { row-gap: 20px; }
@media (max-width: 600px) {
  .feature-grid, .footer-grid, .stack-grid { grid-template-columns: minmax(0, 1fr); }
  .setting-row { flex-wrap: wrap; }
  .hero-actions { flex-wrap: wrap; }
  .hero-lockup { width: 160px; height: 40px; }
  .setting-foot { flex-wrap: wrap; gap: 10px; }
}
</style>
