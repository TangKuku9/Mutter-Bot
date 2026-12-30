<template>
  <el-card shadow="never" class="ai-section ai-context-card" data-section="context">
    <div class="ai-section-heading">
      <el-icon><ChatDotRound /></el-icon>
      <div>
        <h3>上下文与记忆</h3>
        <p>控制普通 @ 回复与私聊参考多少内容。</p>
      </div>
    </div>
    <div class="ai-context-grid ai-fields">
      <AiSettingField
        label="回复输出上限"
        control-id="ai-output-tokens"
        help-key="maxTokens"
        hint="每次回复的输出预算；择机判定使用自己的设置。"
        @help="openHelp"
      >
        <el-input-number
          :key="String(formBusy)"
          id="ai-output-tokens"
          v-model="form.maxTokens"
          :min="64"
          :max="32768"
          :step="256"
          :precision="0"
          :controls="false"
        />
        <span class="ai-unit">Token</span>
      </AiSettingField>
      <AiSettingField
        label="历史消息条数"
        control-id="ai-history"
        help-key="maxContextMessages"
        hint="保留最近的历史消息帮助衔接对话。"
        @help="openHelp"
      >
        <el-input-number
          :key="String(formBusy)"
          id="ai-history"
          v-model="form.maxContextMessages"
          :min="2"
          :max="100"
          :precision="0"
          :controls="false"
        />
        <span class="ai-unit">条</span>
      </AiSettingField>
      <AiSettingField
        label="附图张数"
        control-id="ai-attached-images"
        help-key="maxAttachedImages"
        hint="0 表示不附图，实际附图需符合模型支持的格式。"
        @help="openHelp"
      >
        <el-input-number
          :key="String(formBusy)"
          id="ai-attached-images"
          v-model="form.maxAttachedImages"
          :min="0"
          :max="form.ceilingAttachedImages || 10"
          :precision="0"
          :controls="false"
        />
        <span class="ai-unit">张</span>
      </AiSettingField>
      <AiSettingField
        label="群记忆用于回复"
        control-id="ai-group-memory"
        help-key="groupMemoryInjectionEnabled"
        hint="参考群管理中维护的记忆；私聊不使用群记忆。"
        @help="openHelp"
      >
        <el-switch id="ai-group-memory" v-model="form.groupMemoryInjectionEnabled" aria-label="群记忆用于回复" />
        <span class="ai-unit">{{ form.groupMemoryInjectionEnabled ? '已开启' : '已关闭' }}</span>
      </AiSettingField>
    </div>
    <el-collapse v-model="advancedOpen" class="ai-budget-collapse">
      <el-collapse-item name="capacity">
        <template #title>
          <span>容量与输入预算</span>
          <small>{{ formatTokens(budget.input) }} / {{ formatTokens(budget.context) }} Token</small>
        </template>
        <div class="ai-context-grid ai-fields">
          <AiSettingField
            label="模型上下文容量"
            control-id="ai-context-capacity"
            help-key="contextWindowTokens"
            hint="按服务商公布的模型容量填写。"
            @help="openHelp"
          >
            <el-input-number
              :key="String(formBusy)"
              id="ai-context-capacity"
              v-model="form.contextWindowTokens"
              :min="4096"
              :max="1048576"
              :step="4096"
              :precision="0"
              :controls="false"
            />
            <span class="ai-unit">Token</span>
          </AiSettingField>
          <AiSettingField
            label="输入预算"
            control-id="ai-input-tokens"
            help-key="maxInputTokens"
            hint="历史、当前消息、系统提示词和图片共用这段预算。"
            @help="openHelp"
          >
            <el-input-number
              :key="String(formBusy)"
              id="ai-input-tokens"
              v-model="form.maxInputTokens"
              :min="512"
              :max="Math.max(512, budget.availableInput)"
              :step="512"
              :precision="0"
              :controls="false"
            />
            <span class="ai-unit">Token</span>
          </AiSettingField>
        </div>
        <div class="ai-budget-summary">
          <div>
            <span>已分配容量</span>
            <span>
              {{ formatTokens(budget.input + budget.output + budget.reserve) }} / {{ formatTokens(budget.context) }} Token
            </span>
          </div>
          <el-progress
            :percentage="budget.percent"
            :status="budget.error ? 'exception' : undefined"
            :stroke-width="6"
            :show-text="false"
            aria-label="已分配模型容量"
          />
          <p>
            输入 {{ formatTokens(budget.input) }} · 输出 {{ formatTokens(budget.output) }} · 安全预留
            {{ formatTokens(budget.reserve) }}
          </p>
        </div>
      </el-collapse-item>
    </el-collapse>
  </el-card>
</template>
<script setup>
import { ChatDotRound } from '@element-plus/icons-vue'
import AiSettingField from './AiSettingField.vue'
defineProps({ formBusy: Boolean, budget: Object })
const form = defineModel({ type:Object, required:true })
const emit = defineEmits(['help'])
const openHelp = key => emit('help', key)
const formatTokens = value => Number.isFinite(value) ? value.toLocaleString('zh-CN') : '—'
const advancedOpen = defineModel('advancedOpen', { type:Array, required:true })
</script>
<style scoped src="../styles/aiSection.css"></style>
