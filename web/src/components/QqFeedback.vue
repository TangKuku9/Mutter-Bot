<template>
  <details>
    <summary>回复反馈　{{ feedback.likes ?? '—' }} 赞　{{ feedback.dislikes ?? '—' }} 踩</summary>
    <small v-if="!feedback.latest?.length">暂无反馈。需要 QQ 开放互动事件并配置 InteractionIntent。</small>
    <el-table v-else :data="feedback.latest" size="small">
      <el-table-column label="最近收到反馈的消息 ID" prop="messageId" show-overflow-tooltip />
      <el-table-column label="赞" prop="likes" width="58" />
      <el-table-column label="踩" prop="dislikes" width="58" />
    </el-table>
  </details>
</template>
<script setup>
import { onMounted, ref } from 'vue'
import api from '../api'
const props = defineProps({ group: String })
const feedback = ref({})
onMounted(async () => {
  feedback.value = (await api.get('/qq/feedback', { params: { group: props.group } })).data
})
</script>
<style scoped>
summary { font-weight:600; cursor:pointer; padding:6px 0 }
small { color:var(--el-text-color-secondary) }
</style>
