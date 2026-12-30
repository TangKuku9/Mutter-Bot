<template>
  <el-card shadow="never" class="ai-section" data-section="personality">
    <div class="ai-section-heading">
      <el-icon><User /></el-icon>
      <div>
        <h3>回复风格</h3>
        <p>决定怎么说，也决定说话的分寸。</p>
      </div>
      <el-button link type="primary" :disabled="formBusy" @click="emit('characters')">管理人设</el-button>
    </div>
    <div class="ai-fields">
      <AiSettingField
        label="全局人设"
        control-id="ai-personality"
        help-key="personality"
        hint="群管理中指定的人设优先于这里的全局人设。"
        @help="openHelp"
      >
        <el-select id="ai-personality" v-model="form.personality" clearable placeholder="选择角色人设">
          <el-option
            v-for="character in form.availableCharacters"
            :key="character.name"
            :label="character.displayName"
            :value="character.name"
          >
            <div class="ai-option">
              <span>{{ character.displayName }}</span>
              <small>{{ character.isCustom ? '自定义' : '内置' }}</small>
            </div>
          </el-option>
        </el-select>
      </AiSettingField>
      <AiSettingField
        label="回复随机度"
        control-id="ai-temperature"
        help-key="temperature"
        hint="Temperature 越低越稳定，越高越灵活；部分推理模型使用服务商固定值。"
        @help="openHelp"
      >
        <div class="ai-temperature">
          <el-slider v-model="form.temperature" :min="0" :max="2" :step="0.1" aria-label="回复随机度滑块" />
          <el-input-number
            :key="String(formBusy)"
            id="ai-temperature"
            v-model="form.temperature"
            :min="0"
            :max="2"
            :step="0.1"
            :precision="1"
            :controls="false"
          />
        </div>
      </AiSettingField>
      <AiSettingField label="系统提示词" control-id="ai-system-prompt" help-key="systemPrompt" @help="openHelp">
        <el-input
          id="ai-system-prompt"
          v-model="form.systemPrompt"
          type="textarea"
          :autosize="{ minRows: 4, maxRows: 10 }"
          placeholder="留空则使用内置默认提示词"
        />
        <template #hint>
          <span>{{ form.systemPrompt ? '自定义提示词会替换全局默认提示词。' : '当前使用内置默认提示词。' }}</span>
          <el-button link type="primary" :disabled="formBusy" @click="emit('default-prompt')">
            查看内置默认提示词
          </el-button>
        </template>
      </AiSettingField>
    </div>
  </el-card>
</template>
<script setup>
import { User } from '@element-plus/icons-vue'
import AiSettingField from './AiSettingField.vue'
defineProps({ formBusy: Boolean })
const form = defineModel({ type:Object, required:true })
const emit = defineEmits(['help','characters','default-prompt'])
const openHelp = key => emit('help', key)

</script>
<style scoped src="../styles/aiSection.css"></style>
