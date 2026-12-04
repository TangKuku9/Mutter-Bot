<template>
  <el-input
    :id="id"
    ref="input"
    :model-value="displayValue"
    :type="visible ? 'text' : 'password'"
    :placeholder="placeholder"
    :disabled="disabled || loading"
    :autocomplete="autocomplete"
    :aria-label="ariaLabel"
    :aria-describedby="describedBy || undefined"
    :aria-busy="loading"
    class="secret-value-input"
    @input="onInput"
  >
    <template #suffix>
      <button
        v-if="hasValue"
        type="button"
        class="el-input__icon el-input__password secret-value-toggle"
        :class="{ 'is-loading': loading }"
        :disabled="disabled || loading"
        :aria-label="toggleLabel"
        :title="toggleLabel"
        :aria-pressed="visible"
        @click.stop="toggle"
      >
        <el-icon :size="16"><component :is="loading ? LoadingIcon : (visible ? Hide : View)" /></el-icon>
      </button>
    </template>
  </el-input>
</template>

<script setup>
import { computed, nextTick, ref, watch, onBeforeUnmount } from 'vue'
import { ElMessage } from 'element-plus'
import { Hide, Loading as LoadingIcon, View } from '@element-plus/icons-vue'
import { SECRET_MASK } from '../aiConnections'

const props = defineProps({
  modelValue: { type: String, default: '' },
  reveal: { type: Function, default: null },
  target: { type: String, default: '' },
  targetChangeValue: { type: String, default: '' },
  id: { type: String, default: '' },
  ariaLabel: { type: String, default: '' },
  describedBy: { type: String, default: '' },
  placeholder: { type: String, default: '' },
  disabled: { type: Boolean, default: false },
  autocomplete: { type: String, default: 'new-password' }
})
const emit = defineEmits(['update:modelValue'])

const input = ref(null)
const visible = ref(false), loading = ref(false), revealed = ref('')
let requestVersion = 0, emitting = false, edited = false, fromSaved = false

const masked = computed(() => props.modelValue === SECRET_MASK)
const hasValue = computed(() => props.modelValue.length > 0)
const toggleLabel = computed(() => loading.value ? '正在读取' : visible.value ? '隐藏' : masked.value ? '查看已保存值' : '显示')
// 真实值只留在本组件内：父表单始终持有原掩码，除非用户明确编辑成新值。
const displayValue = computed(() => visible.value && masked.value ? revealed.value : props.modelValue)

const clearView = () => {
  requestVersion++
  visible.value = false
  loading.value = false
  revealed.value = ''
}
const scrub = () => {
  clearView()
  edited = false
  fromSaved = false
}
const onInput = value => {
  // 查看后继续编辑会明确替换密钥；全手输的新值不属于 fromSaved，仍按各表单原有规则提交。
  edited = true
  emitting = true
  emit('update:modelValue', value)
  nextTick(() => { emitting = false })
}
const toggle = async () => {
  if (props.disabled || loading.value) return
  if (visible.value) { clearView(); return }
  if (!masked.value || !props.reveal) { visible.value = true; return }

  clearView()
  const version = requestVersion
  loading.value = true
  try {
    const value = await props.reveal()
    if (version !== requestVersion) return
    if (typeof value !== 'string') throw new Error('未读取到已保存值')
    revealed.value = value
    visible.value = true
    edited = false
    fromSaved = true
    await nextTick()
    input.value?.focus()
  } catch (failure) {
    if (version !== requestVersion) return
    visible.value = false
    revealed.value = ''
    ElMessage.error(failure.response?.data?.error || failure.message || '读取已保存值失败，请重新填写')
  } finally {
    if (version === requestVersion) loading.value = false
  }
}

watch(() => props.modelValue, value => {
  // 忽略本次输入的父值回写；外部配置切换或保存后回读仍丢弃查看态。
  if (!emitting && !(edited && value !== SECRET_MASK)) scrub()
})
watch(() => props.target, (value, previous) => {
  if (value === previous) return
  // 已查看值派生出的编辑内容不能跟随新目标；全手输的新值仍由表单自己的规则处理。
  const derived = fromSaved && edited && props.modelValue.length > 0 && !masked.value
  scrub()
  if (derived) {
    emit('update:modelValue', props.targetChangeValue)
    nextTick(scrub)
  }
})
onBeforeUnmount(scrub)

defineExpose({ hide: scrub })
</script>

<style scoped>
.secret-value-toggle {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 24px;
  height: 24px;
  padding: 0;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--el-text-color-placeholder);
  cursor: pointer;
}
.secret-value-toggle:hover { color: var(--el-color-primary); }
.secret-value-toggle:disabled { cursor: not-allowed; opacity: .5; }
.secret-value-toggle.is-loading .el-icon { animation: secret-value-spin 1s linear infinite; }
@keyframes secret-value-spin { to { transform: rotate(360deg); } }
</style>
