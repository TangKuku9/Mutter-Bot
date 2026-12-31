<template>
  <el-button :loading="saving" @click="save">保存为模板</el-button>
</template>
<script setup>
import { ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { taskContentError, taskOptions } from '../scheduledTasks'
import api from '../api'

const props = defineProps({ options: Object, customModel: Boolean })
const emit = defineEmits(['saved'])
const saving = ref(false)
async function save() {
  const options = taskOptions(props.options, props.customModel, true)
  const error = taskContentError(options, props.customModel)
  if (error) return ElMessage.warning(error)
  const result = await ElMessageBox.prompt('保存执行计划和任务内容，不包含目标群、启用状态和单次日期。', '保存为模板', {
    inputValue: options.name, inputPlaceholder: '模板名称', confirmButtonText: '保存模板', cancelButtonText: '取消',
    inputValidator: value => !!value?.trim() && value.length <= 80 || '请输入 1 至 80 字的模板名称'
  }).catch(() => null)
  if (!result) return
  saving.value = true
  try {
    options.name = result.value.trim()
    await api.post('/scheduled-tasks/templates', { options })
    ElMessage.success('已保存到「任务模板」，原任务不变')
    emit('saved')
  } catch { /* API 提示 */ }
  finally { saving.value = false }
}
</script>
