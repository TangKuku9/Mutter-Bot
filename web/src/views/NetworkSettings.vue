<template>
  <div :class="{ standalone: !embedded }">
    <h3 v-if="!embedded">出站连接</h3>
          <div class="ai-network-outlet">
            <el-alert v-if="network.loadFailed" type="warning" :closable="false" show-icon
              title="网络出口设置读取失败，当前开关不代表真实状态。">
              <el-button link type="primary" :loading="network.loading" @click="loadNetwork">重新读取</el-button>
            </el-alert>
            <div class="ai-search-master">
              <span>允许使用系统代理</span>
              <el-switch v-model="network.allowSystemProxy" aria-label="允许使用系统代理" :loading="network.loading" :disabled="network.loadFailed || network.loading || network.saving" />
            </div>
            <small>
              默认直连并在建连时校验目标地址；开启后 AI、搜索、图片与更新请求会走系统或环境代理，目标由代理解析，仅在你信任代理时开启。
            </small>
            <el-button size="small" :loading="network.saving" :disabled="network.loadFailed || network.loading" @click="saveNetwork">保存网络设置</el-button>
          </div>
  </div>
</template>
<script setup>
import { ref, onMounted, computed } from 'vue'
import { ElMessage } from 'element-plus'
import api from '../api'
import { useUnsavedChanges } from '../useUnsavedChanges'

defineProps({ embedded: Boolean })
const baseline = ref(null)
// 出站网络设置独立于 AI 配置保存：它是全局开关，切换后立即对后续请求生效。
const network = ref({ allowSystemProxy: false, loading: true, saving: false, loadFailed: false })
const loadNetwork = async () => {
  network.value.loading = true
  try {
    const { data } = await api.get('/config/network', { skipErrorMessage: true })
    network.value.allowSystemProxy = baseline.value = !!data?.allowSystemProxy
    network.value.loadFailed = false
  } catch { network.value.loadFailed = true }
  finally { network.value.loading = false }
}
const saveNetwork = async () => {
  if (network.value.loading || network.value.loadFailed || network.value.saving) return
  network.value.saving = true
  try {
    await api.put('/config/network', { allowSystemProxy: network.value.allowSystemProxy })
    baseline.value = network.value.allowSystemProxy
    ElMessage.success('网络出口设置已保存')
  } catch { /* API 层提示错误 */ }
  finally { network.value.saving = false }
}

useUnsavedChanges(computed(() => baseline.value != null && baseline.value !== network.value.allowSystemProxy))
onMounted(loadNetwork)
</script>
<style scoped>
.standalone { background:var(--panel-surface); padding:22px; border:1px solid var(--panel-border-soft); border-radius:12px }
.standalone h3 { margin:0 0 16px; font-size:16px }
.ai-search-master { display:flex; gap:12px; align-items:center }
.ai-network-outlet { display: flex; align-items: center; flex-wrap: wrap; gap: 10px 16px; padding: 12px 16px; border: 1px dashed var(--panel-border-soft); border-radius: 10px; }
.ai-network-outlet small { flex: 1; min-width: min(240px, 100%); color: var(--panel-text-muted); font-size: 12px; line-height: 1.7; }
</style>
