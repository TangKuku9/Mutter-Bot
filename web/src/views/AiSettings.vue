<template>
  <div class="ai-settings" v-loading="loading">
    <el-alert
      v-if="loadError"
      type="warning"
      :closable="false"
      show-icon
      class="ai-load-error"
      title="暂时无法读取配置，当前内容已保留。"
    >
      <el-button link type="primary" @click="reloadConfig">重新读取</el-button>
    </el-alert>
    <el-card shadow="never" class="ai-preset-card">
      <div class="ai-heading">
        <div>
          <div class="ai-title">
            <h2>AI 配置</h2>
            <el-tag v-if="ready" size="small" :type="isDirty ? 'warning' : 'info'">
              {{ isDirty ? '有未保存修改' : '已读取配置' }}
            </el-tag>
          </div>
          <p>连接模型，调整回复风格与信息来源。</p>
        </div>
        <div class="ai-actions">
          <el-button :disabled="!ready || formBusy" @click="openHelp('configPreset')">参数说明</el-button>
          <el-button :icon="Collection" :disabled="!ready || formBusy || presetsLoading" @click="openManagePresets">
            预设库
          </el-button>
          <el-button :icon="FolderAdd" :disabled="!ready || formBusy || !!formError" @click="openSavePreset()">
            存为预设
          </el-button>
        </div>
      </div>
      <div class="ai-preset-toolbar">
        <label for="ai-config-preset">配置预设</label>
        <el-select
          id="ai-config-preset"
          v-model="selectedPresetId"
          clearable
          placeholder="选择已保存的预设"
          :loading="presetsLoading"
          :disabled="formBusy || presetsLoading"
          aria-label="配置预设"
        >
          <el-option v-for="preset in presets" :key="preset.id" :label="preset.name" :value="preset.id">
            <div class="ai-option">
              <span>{{ preset.name }}</span>
              <small>{{ preset.modelName || '未填模型' }}</small>
            </div>
          </el-option>
        </el-select>
        <el-tooltip :disabled="!selectedPresetUnbound" content="该预设尚未绑定服务商连接，请先在预设库中编辑并选择连接与模型" placement="top">
          <span class="ai-preset-apply">
            <el-button
              :disabled="!selectedPresetId || formBusy || !selectedPreset?.providerConnectionId"
              :loading="applyingPreset"
              @click="applySelectedPreset()"
            >
              应用并保存
              <el-icon class="ai-action-icon"><ArrowRight /></el-icon>
            </el-button>
          </span>
        </el-tooltip>
      </div>
      <div v-if="selectedPreset" class="ai-preset-note">
        <el-tag size="small" :type="selectedPreset.providerConnectionId ? 'info' : 'warning'">{{ connectionLabel(selectedPreset.providerConnectionId) }}</el-tag>
        <el-tag v-if="selectedPresetApplied" size="small" type="success">已应用</el-tag>
        <span>{{ selectedPreset.description || '应用后立即保存当前 AI 配置。' }}</span>
        <span v-if="selectedPreset.personalityMissing" class="ai-warning">人设「{{ selectedPreset.personality }}」已不存在</span>
      </div>
      <p class="ai-preset-footnote">AI 预设应用后立即生效；保存为预设只记录当前表单，不改变正在使用的配置。</p>
      <el-alert v-if="presetsError" type="warning" :closable="false" show-icon title="预设暂时无法读取">
        <el-button link type="primary" @click="loadPresets">重新读取预设</el-button>
      </el-alert>
    </el-card>

    <el-form :model="form" :disabled="formBusy" label-position="top" class="ai-settings-form">
      <div class="ai-primary-grid">
        <el-card shadow="never" class="ai-section" data-section="connection">
          <div class="ai-section-heading">
            <el-icon><Connection /></el-icon>
            <div>
              <h3>模型连接</h3>
              <p>设置服务商、接口和模型。</p>
            </div>
            <el-button link type="primary" :disabled="formBusy" @click="connectionManager?.open(selectedConnection)">管理服务商</el-button>
          </div>
          <div class="ai-fields">
            <ProviderModelPicker v-model:connection-id="form.providerConnectionId" v-model:model-name="form.modelName"
              :connections="form.connections" :disabled="formBusy" @change="connectionChanged" />
            <div class="ai-connection-actions">
              <el-button :disabled="formBusy" @click="connectionManager?.openCreate()">添加服务商</el-button>
              <el-button :disabled="formBusy || !selectedConnection || !selectedModel" :loading="connectionTesting" @click="testCurrentModel">测试当前模型</el-button>
            </div>
            <p v-if="selectedConnection" class="hint ai-connection-address">{{ selectedConnection.apiBaseUrl }}</p>
            <el-switch v-model="form.fallbackEnabled" active-text="启用备用模型" @change="toggleFallback" />
            <template v-if="form.fallbackEnabled">
              <p class="hint">主模型限流、拒绝访问或无法建立连接时，允许将本次对话和附件发送给下方模型。超时和结果不明时不会重发。备用模型不调用内建联网。</p>
              <ProviderModelPicker v-model:connection-id="form.fallbackConnectionId" v-model:model-name="form.fallbackModelName"
                id-prefix="fallback" :connections="form.connections" :remember-recent="false" :disabled="formBusy" />
            </template>
            <el-alert v-if="connectionTestResult" :title="connectionTestResult" type="success" :closable="false" />
          </div>
        </el-card>
        <el-card shadow="never" class="ai-section" data-section="personality">
          <div class="ai-section-heading">
            <el-icon><User /></el-icon>
            <div>
              <h3>回复风格</h3>
              <p>决定怎么说，也决定说话的分寸。</p>
            </div>
            <el-button link type="primary" :disabled="formBusy" @click="manageDialog = true">管理人设</el-button>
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
                <el-button link type="primary" :disabled="formBusy" @click="defaultPromptDialog = true">
                  查看内置默认提示词
                </el-button>
              </template>
            </AiSettingField>
          </div>
        </el-card>
      </div>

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

      <el-card shadow="never" class="ai-section ai-search-card" data-section="search">
        <div class="ai-section-heading">
          <el-icon><Search /></el-icon>
          <div>
            <h3>联网与检索</h3>
            <p>需要时效信息时，为回复补充资料。</p>
          </div>
          <div class="ai-search-master">
            <span>联网搜索</span>
            <ParamHelpButton :label="helpLabel('webSearchEnabled')" @click="openHelp('webSearchEnabled')" />
            <el-switch v-model="form.webSearchEnabled" aria-label="联网搜索总开关" />
          </div>
        </div>
        <div class="ai-search-content">
          <p><router-link :to="{ path: '/groups', query: { markdown: '1' } }">设置来源链接与配图的 QQ Markdown 输出</router-link></p>
          <AiSettingField
            label="优先检索通道"
            control-id="ai-search-route"
            help-key="externalSearchEnabled"
            hint="独立服务先检索再交给模型；内建通道需要模型服务商支持。"
            @help="openHelp"
          >
            <el-radio-group
              id="ai-search-route"
              v-model="form.externalSearch.enabled"
              aria-labelledby="ai-search-route-label"
              class="ai-search-route"
            >
              <el-radio-button :value="false">模型内建搜索</el-radio-button>
              <el-radio-button :value="true">独立搜索服务</el-radio-button>
            </el-radio-group>
          </AiSettingField>
          <el-alert
            v-if="!form.webSearchEnabled"
            type="info"
            :closable="false"
            show-icon
            title="联网搜索已关闭。通道参数可先配置，开启总开关并保存后生效。"
          />
          <div class="ai-search-probe">
            <el-button :loading="probing" :disabled="formBusy" @click="probeWebSearch()">检测联网搜索</el-button>
            <small>
              用当前表单的地址与模型实测「模型内建搜索」；独立搜索服务优先，内建策略仅在关闭独立搜索或开启失败兜底时生效。
            </small>
          </div>
          <div class="ai-network-outlet">
            <el-alert v-if="network.loadFailed" type="warning" :closable="false" show-icon
              title="网络出口设置读取失败，当前开关不代表真实状态。">
              <el-button link type="primary" :loading="network.loading" @click="loadNetwork">重新读取</el-button>
            </el-alert>
            <div class="ai-search-master">
              <span>允许使用系统代理</span>
              <el-switch v-model="network.allowSystemProxy" aria-label="允许使用系统代理" :loading="network.loading" :disabled="network.loadFailed || network.loading" />
            </div>
            <small>
              默认直连并在建连时校验目标地址；开启后 AI、搜索、图片与更新请求会走系统或环境代理，目标由代理解析，仅在你信任代理时开启。
            </small>
            <el-button size="small" :loading="network.saving" :disabled="network.loadFailed || network.loading" @click="saveNetwork">保存网络设置</el-button>
          </div>
          <template v-if="form.externalSearch.enabled">
            <div class="ai-search-fields ai-fields">
              <AiSettingField
                label="搜索服务商"
                control-id="ai-search-provider"
                help-key="externalSearchProvider"
                :hint="esProviderHint"
                @help="openHelp"
              >
                <el-select id="ai-search-provider" v-model="form.externalSearch.provider" @change="onSearchProviderChange">
                  <el-option v-for="provider in ES_PROVIDERS" :key="provider.id" :label="provider.name" :value="provider.id" />
                </el-select>
              </AiSettingField>
              <AiSettingField
                label="服务地址"
                control-id="ai-search-url"
                help-key="externalSearchBaseUrl"
                hint="自建和自定义通道需填写地址；其他服务商可留空使用默认端点。"
                @help="openHelp"
              >
                <el-input id="ai-search-url" v-model="form.externalSearch.baseUrl" :placeholder="esBaseUrlPlaceholder" />
              </AiSettingField>
              <AiSettingField
                label="搜索 API Key"
                control-id="ai-search-key"
                help-key="externalSearchApiKey"
                :hint="
                  form.externalSearch.provider === 'searxng'
                    ? 'SearXNG 不使用密钥。'
                    : 'Key 为当前服务商专属，切换服务商后必须重新填写；留空或保持打码值表示不修改，页面不回显明文。点击小眼睛可查看已保存值，收起后继续打码。'
                "
                @help="openHelp"
              >
                <SecretValueInput
                  ref="searchKeyInput"
                  id="ai-search-key"
                  v-model="form.externalSearch.apiKey"
                  :target="`${form.externalSearch.provider}:${form.externalSearch.baseUrl}:${searchKeyVersion}`"
                  target-change-value=""
                  :reveal="revealSearchKey"
                  :disabled="form.externalSearch.provider === 'searxng'"
                  aria-label="搜索 API Key"
                  autocomplete="new-password"
                  :placeholder="esApiKeyPlaceholder"
                />
              </AiSettingField>
              <div class="ai-search-test">
                <el-button :loading="esProbing" :disabled="formBusy" @click="probeExternalSearch">测试搜索</el-button>
                <ParamHelpButton :label="helpLabel('externalSearchTest')" @click="openHelp('externalSearchTest')" />
                <p>
                  最近验证：{{ esTargetStale ? '参数已变更，需重新测试' : (form.externalSearchStatus.verifiedAt ? fmt(form.externalSearchStatus.verifiedAt) : '尚未验证') }}
                </p>
                <small>使用当前表单实测，不会保存配置。</small>
              </div>
            </div>
            <el-alert
              v-if="esKeyMissing"
              type="warning"
              :closable="false"
              show-icon
              title="当前搜索服务商还需要 API Key：填写后保存，独立搜索才会生效。"
            />
            <el-collapse v-model="searchAdvancedOpen" class="ai-budget-collapse">
              <el-collapse-item name="search-advanced">
                <template #title>
                  <span>检索与容错</span>
                  <small>结果条数、超时与失败兜底</small>
                </template>
                <div class="ai-context-grid ai-fields">
                  <AiSettingField
                    label="检索结果条数"
                    control-id="ai-search-count"
                    help-key="externalSearchLimits"
                    hint="更多资料会占用更多上下文。"
                    @help="openHelp"
                  >
                    <el-input-number
                      :key="String(formBusy)"
                      id="ai-search-count"
                      v-model="form.externalSearch.maxResults"
                      :min="1"
                      :max="10"
                      :precision="0"
                      :controls="false"
                    />
                    <span class="ai-unit">条</span>
                  </AiSettingField>
                  <AiSettingField
                    label="检索超时"
                    control-id="ai-search-timeout"
                    help-key="externalSearchLimits"
                    hint="超过等待时间按检索失败处理。"
                    @help="openHelp"
                  >
                    <el-input-number
                      :key="String(formBusy)"
                      id="ai-search-timeout"
                      v-model="form.externalSearch.timeoutSeconds"
                      :min="1"
                      :max="30"
                      :precision="0"
                      :controls="false"
                    />
                    <span class="ai-unit">秒</span>
                  </AiSettingField>
                  <AiSettingField
                    label="失败兜底内建通道"
                    control-id="ai-search-fallback"
                    help-key="externalSearchFallback"
                    hint="独立检索失败时再尝试内建通道；0 条结果不触发兜底。"
                    @help="openHelp"
                  >
                    <el-switch
                      id="ai-search-fallback"
                      v-model="form.externalSearch.fallbackToBuiltin"
                      aria-label="独立检索失败时回退内建搜索"
                    />
                  </AiSettingField>
                </div>
              </el-collapse-item>
            </el-collapse>
          </template>
          <div v-else class="ai-builtin-search">
            <div>
              <h4>模型内建搜索</h4>
              <p v-if="form.webSearchShape">当前策略：{{ shapeLabel(form.webSearchShape) }}</p>
              <p v-else>尚未选用实测策略，当前按 API 地址推断。</p>
              <small v-if="form.webSearchShape">
                {{ builtinTextLabel }} ·
                {{
                  builtinImageCapable === true
                    ? '带图已验证'
                    : builtinImageCapable === false
                      ? '带图请求被拒'
                      : '带图未确认'
                }}
              </small>
            </div>
          </div>
          <AiSettingField
            label="带图时联网"
            control-id="ai-image-search-mode"
            help-key="webSearchImageMode"
            hint="单次请求不能同时看图与搜索时，选择是否增加一次调用来确保检索。"
            @help="openHelp"
          >
            <el-select id="ai-image-search-mode" v-model="form.webSearchImageMode">
              <el-option label="跟随能力" value="auto" />
              <el-option label="确保联网" value="two_stage" />
              <el-option label="关闭带图联网" value="off" />
            </el-select>
          </AiSettingField>
        </div>
      </el-card>

      <el-alert v-if="ready && formError" :title="formError" type="error" :closable="false" show-icon class="ai-form-error" />
      <div class="ai-save-bar">
        <div class="ai-save-status" aria-live="polite">
          <span :class="{ 'is-dirty': isDirty }"></span>
          {{ !ready ? '等待读取配置' : isDirty ? '有修改未保存' : '当前设置已保存' }}
        </div>
        <div class="ai-actions">
          <el-button :disabled="formBusy" :icon="Refresh" @click="reloadConfig">重新加载</el-button>
          <el-button
            type="primary"
            :loading="saving"
            :disabled="formBusy || !isDirty || !!formError"
            :icon="Check"
            @click="save()"
          >
            保存配置
          </el-button>
        </div>
      </div>
    </el-form>

    <!-- 人设管理 -->
    <el-dialog :style="dialogStyle" append-to-body v-model="manageDialog" title="人设管理" width="720px">
      <el-table :data="form.availableCharacters" size="small">
        <el-table-column prop="displayName" label="名称" width="120">
          <template #default="{ row }">
            {{ row.displayName }}
            <el-tag v-if="row.isCustom" size="small" type="warning">自定义</el-tag>
            <el-tag v-else size="small" type="info">内置</el-tag>
          </template>
        </el-table-column>
        <el-table-column prop="name" label="标识" width="100" />
        <el-table-column prop="description" label="描述" min-width="160" show-overflow-tooltip />
        <el-table-column label="操作" width="130">
          <template #default="{ row }">
            <el-button size="small" link type="primary" @click="openEdit(row)">{{ row.isCustom ? '编辑' : '查看' }}</el-button>
            <el-popconfirm
              v-if="row.isCustom"
              title="删除后引用该人设的配置将回退为默认，确认删除？"
              @confirm="removeCharacter(row)"
            >
              <template #reference>
                <el-button size="small" link type="danger">删除</el-button>
              </template>
            </el-popconfirm>
          </template>
        </el-table-column>
      </el-table>
      <template #footer>
        <el-button type="primary" @click="openEdit(null)">新增自定义人设</el-button>
        <el-button @click="manageDialog = false">关闭</el-button>
      </template>
    </el-dialog>

    <!-- 人设编辑/查看 -->
    <el-dialog :style="dialogStyle" append-to-body v-model="editDialog" :title="editTitle" width="560px">
      <el-form :model="charForm" label-position="top" v-if="charForm" :disabled="charSaving">
        <el-form-item label="标识" required>
          <el-input
            v-model="charForm.name"
            :disabled="charReadonly || editing"
            placeholder="英文标识，如 waifu，保存后不可改"
            maxlength="32"
          />
        </el-form-item>
        <el-form-item label="名称" required>
          <el-input v-model="charForm.displayName" :disabled="charReadonly" placeholder="显示名称，如 温柔学姐" />
        </el-form-item>
        <el-form-item label="描述">
          <el-input v-model="charForm.description" :disabled="charReadonly" placeholder="一句话简介，供列表展示" />
        </el-form-item>
        <el-form-item label="角色提示词">
          <el-input
            v-model="charForm.systemPrompt"
            :disabled="charReadonly"
            type="textarea"
            :rows="6"
            placeholder="设定角色身份、语气与行为规则，选中该人设后追加到系统提示词"
          />
        </el-form-item>
      </el-form>
      <template #footer v-if="!charReadonly">
        <el-button @click="editDialog = false">取消</el-button>
        <el-button type="primary" :loading="charSaving" @click="saveCharacter">保存</el-button>
      </template>
    </el-dialog>

    <!-- 保存为预设 -->
    <el-dialog :style="dialogStyle" append-to-body v-model="savePresetDialog" title="保存为预设" width="520px">
      <el-form :model="presetForm" label-position="top" :disabled="presetSaving">
        <el-form-item label="名称" required>
          <el-input v-model="presetForm.name" maxlength="40" show-word-limit placeholder="例如：群聊日常、深度推理" />
        </el-form-item>
        <el-form-item label="备注">
          <el-input v-model="presetForm.description" maxlength="200" show-word-limit placeholder="可选，用来区分用途" />
        </el-form-item>
        <el-alert title="预设保存服务商与模型的引用，密钥由服务商连接统一管理。" type="info" :closable="false" />
      </el-form>
      <template #footer>
        <el-button @click="savePresetDialog = false">取消</el-button>
        <el-button type="primary" :loading="presetSaving" @click="savePreset">保存</el-button>
      </template>
    </el-dialog>

    <!-- 重命名预设 -->
    <el-dialog :style="dialogStyle" append-to-body v-model="editPresetDialog" title="编辑预设" width="520px">
      <el-form :model="presetEditForm" label-position="top" :disabled="presetSaving">
        <el-form-item label="名称" required>
          <el-input v-model="presetEditForm.name" maxlength="40" show-word-limit />
        </el-form-item>
        <el-form-item label="备注">
          <el-input v-model="presetEditForm.description" maxlength="200" show-word-limit />
        </el-form-item>
        <ProviderModelPicker v-model:connection-id="presetEditForm.providerConnectionId" v-model:model-name="presetEditForm.modelName"
          id-prefix="preset-edit" :connections="form.connections" :disabled="presetSaving" :remember-recent="false" />
        <p class="hint">修改连接与模型会保留预设原有的人设和行为参数。</p>
        <p class="hint">切换连接或模型后需要重新检测联网搜索。</p>
      </el-form>
      <template #footer>
        <el-button @click="editPresetDialog = false">取消</el-button>
        <el-button type="primary" :loading="presetSaving" @click="savePresetMeta">保存</el-button>
      </template>
    </el-dialog>

    <!-- 预设管理 -->
    <el-dialog :style="dialogStyle" append-to-body v-model="managePresetDialog" title="AI 配置预设" width="760px">
      <p class="ai-library-intro">保存不同模型与用途的整套配置，需要时应用并保存。</p>
      <el-alert v-if="presetsError" type="warning" title="预设暂时无法读取" :closable="false">
        <el-button link type="primary" @click="loadPresets">重新读取</el-button>
      </el-alert>
      <el-empty v-else-if="!presets.length" description="还没有配置预设" :image-size="64" />
      <div v-else class="ai-preset-list" v-loading="presetsLoading || presetSaving || applyingPreset">
        <article v-for="row in presets" :key="row.id" class="ai-preset-item">
          <div class="ai-preset-item-title">
            <strong>{{ row.name }}</strong>
            <el-tag v-if="!row.isValid" size="small" type="danger">数据损坏</el-tag>
            <el-tag size="small" :type="row.providerConnectionId ? 'info' : 'warning'">{{ connectionLabel(row.providerConnectionId) }}</el-tag>
          </div>
          <p v-if="row.description" class="ai-preset-description">{{ row.description }}</p>
          <div class="ai-preset-details">
            <span>{{ row.modelName || '未填模型' }}</span>
            <span>{{ row.personalityDisplayName || '未指定人设' }}{{ row.personalityMissing ? '（已失效）' : '' }}</span>
            <span>
              {{ row.webSearchEnabled ? '联网开启' : '联网关闭'
              }}{{ row.webSearchEnabled && row.webSearchShape ? ` · ${shapeShortLabel(row.webSearchShape)}` : '' }}
            </span>
          </div>
          <p class="probe-desc ai-preset-address">{{ row.apiBaseUrl || '未填地址' }}</p>
          <div class="ai-preset-item-footer">
            <small>更新于 {{ fmt(row.updatedAt) }}</small>
            <div class="ai-preset-item-actions">
              <el-tooltip :disabled="!!row.providerConnectionId" content="该预设尚未绑定服务商连接，请先编辑并选择连接与模型" placement="top">
                <span class="ai-preset-apply">
                  <el-button
                    size="small"
                    type="primary"
                    plain
                    :disabled="formBusy || !row.isValid || !row.providerConnectionId"
                    @click="applyPresetById(row.id, true)"
                  >
                    应用并保存
                  </el-button>
                </span>
              </el-tooltip>
              <el-dropdown trigger="click" :disabled="formBusy" @command="(command) => presetCommand(command, row)">
                <el-button size="small" :disabled="formBusy" :aria-label="`${row.name}的更多操作`">
                  更多操作
                  <el-icon class="ai-action-icon"><ArrowDown /></el-icon>
                </el-button>
                <template #dropdown>
                  <el-dropdown-menu>
                    <el-dropdown-item command="rename">编辑预设</el-dropdown-item>
                    <el-dropdown-item command="overwrite" :disabled="!!formError">用当前表单覆盖</el-dropdown-item>
                    <el-dropdown-item command="duplicate">复制预设</el-dropdown-item>
                    <el-dropdown-item command="remove" divided>删除预设</el-dropdown-item>
                  </el-dropdown-menu>
                </template>
              </el-dropdown>
            </div>
          </div>
        </article>
      </div>
      <div class="probe-footnote">覆盖只更新预设；应用会立即覆盖并保存当前配置。</div>
      <template #footer>
        <el-button type="primary" :disabled="formBusy || !!formError" @click="openSavePreset(true)">从当前表单新建</el-button>
        <el-button @click="managePresetDialog = false">关闭</el-button>
      </template>
    </el-dialog>

    <!-- 内置默认系统提示词 -->
    <el-dialog :style="dialogStyle" append-to-body v-model="defaultPromptDialog" title="内置默认系统提示词" width="760px">
      <el-input :model-value="form.defaultSystemPrompt || '未获取到默认提示词'" type="textarea" :rows="14" readonly />
      <div class="probe-footnote">系统提示词留空时使用这段内容；选中「人设」后，角色提示词会在此基础上追加。</div>
      <template #footer>
        <el-button @click="defaultPromptDialog = false">关闭</el-button>
      </template>
    </el-dialog>

    <!-- 联网搜索探测：流式逐项进度 → 完整报告 → 每个已验证形状可一键选用 -->
    <el-dialog
      :style="dialogStyle"
      append-to-body
      v-model="probeDialog"
      title="联网搜索探测报告"
      width="760px"
      @close="cancelProbe"
    >
      <el-alert
        v-if="probeReport?.error"
        :type="probeReport.reachable && !probeReport.authFailed ? 'warning' : 'error'"
        :closable="false"
        show-icon
        :title="probeReport.error"
        style="margin-bottom: 12px"
      />
      <el-alert
        v-if="probeReport && probeTargetChanged"
        type="warning"
        :closable="false"
        show-icon
        title="连接、模型或凭据已变化，请重新检测"
        style="margin-bottom: 12px"
      />

      <template v-if="probePhase === 'running'">
        <div class="probe-progress">
          <div v-if="probeProgress.length === 0" class="probe-progress-item">
            <el-icon class="is-loading"><Loading /></el-icon>
            <div class="probe-progress-main">正在连接上游…</div>
          </div>
          <div v-for="item in probeProgress" :key="item.shape" class="probe-progress-item">
            <el-icon v-if="!item.done" class="is-loading"><Loading /></el-icon>
            <el-icon v-else :color="item.status === 'verified' ? 'var(--el-color-success)' : 'var(--el-text-color-secondary)'">
              <CircleCheck />
            </el-icon>
            <div class="probe-progress-main">
              <code>{{ item.shape }}</code>
              <div class="probe-desc">{{ item.description }}</div>
            </div>
            <el-tag v-if="item.done" size="small" :type="verdictType(item.status)">{{ verdictLabel(item.status) }}</el-tag>
          </div>
        </div>
      </template>

      <template v-else-if="probeReport?.results?.length">
        <div class="probe-summary">
          <b>{{ verifiedCount }}</b> 个文字联网策略已验证，{{ noEvidenceCount }} 个证据不足。
        </div>
        <el-table :data="probeReport.results" size="small">
          <el-table-column label="请求形状" min-width="190">
            <template #default="{ row }">
              <code style="font-size: 12px">{{ row.shape }}</code>
              <div class="probe-desc">{{ row.description }}</div>
            </template>
          </el-table-column>
          <el-table-column label="判定" width="120">
            <template #default="{ row }">
              <el-tag size="small" :type="verdictType(row.status)">{{ verdictLabel(row.status) }}</el-tag>
            </template>
          </el-table-column>
          <el-table-column label="带图" width="110">
            <template #default="{ row }">
              <el-tag size="small" :type="imageVerdictType(row.imageStatus)">{{ imageVerdictLabel(row.imageStatus) }}</el-tag>
              <div v-if="row.imageNote" class="probe-desc">{{ row.imageNote }}</div>
            </template>
          </el-table-column>
          <el-table-column label="依据" min-width="220">
            <template #default="{ row }">
              <span>{{ row.note || '-' }}</span>
              <div v-if="row.groundingField" class="probe-desc">证据字段：{{ row.groundingField }}</div>
              <div v-if="row.evidence" class="probe-desc">证据类型：{{ evidenceLabel(row.evidence) }}</div>
            </template>
          </el-table-column>
          <el-table-column label="操作" width="88" fixed="right">
            <template #default="{ row }">
              <el-button v-if="form.webSearchShape === row.shape" size="small" type="success" plain disabled>已选用</el-button>
              <el-tooltip v-else :disabled="row.status === 'verified'" content="该形状未通过实测，不能选用" placement="top">
                <span>
                  <el-button size="small" type="primary" :disabled="row.status !== 'verified' || probeTargetChanged || formBusy" @click="applyProbe(row)">
                    选用
                  </el-button>
                </span>
              </el-tooltip>
            </template>
          </el-table-column>
        </el-table>
        <div class="probe-footnote">
          上游返回有效的网页结果或结构化引用时，文字联网通过验证。带图联网还需要答对随机图片。
          「选用」会保存策略并开启联网搜索。
        </div>
        <div v-if="canSuggestExternalSearch" class="probe-footnote">
          可在「优先检索通道」选择「独立搜索服务」，配置后点「测试搜索」。
        </div>
      </template>

      <el-alert v-else-if="!probeReport?.error" type="info" :closable="false" show-icon title="尚未收到探测结果" />

      <template #footer>
        <el-button v-if="canRunFullProbe" :disabled="formBusy" @click="probeWebSearch(true)">完整检测</el-button>
        <el-button @click="probeDialog = false">关闭</el-button>
      </template>
    </el-dialog>

    <!-- 独立搜索服务测试：用表单当前值实测一次检索，不需要先保存 -->
    <el-dialog
      :style="dialogStyle"
      append-to-body
      v-model="esProbeDialog"
      title="测试搜索 · 独立搜索服务"
      width="640px"
      @close="cancelEsProbe"
    >
      <template v-if="esProbing">
        <div class="probe-summary">正在用表单当前值实测一次检索（不经缓存、不会保存配置），请稍候……</div>
        <div class="probe-progress">
          <div class="probe-progress-item">
            <el-icon class="is-loading"><Loading /></el-icon>
            <div class="probe-progress-main">正在请求 {{ esProviderName(form.externalSearch.provider) }}……</div>
          </div>
        </div>
      </template>

      <template v-else-if="esProbeError">
        <el-alert type="error" :closable="false" show-icon :title="esProbeError" />
        <div class="probe-footnote">请修正后重试；测试不保存任何配置。</div>
      </template>

      <template v-else-if="esProbeResult">
        <div class="es-verdict">
          <el-tag :type="esVerdictType(esProbeResult.verdict)">{{ esVerdictLabel(esProbeResult.verdict) }}</el-tag>
          <span>{{ esProbeResult.detail }}</span>
        </div>
        <div v-if="esHits.length" class="es-hits">
          <template v-for="(h, index) in esHits" :key="h.safeUrl || `unsafe-${index}`">
            <a v-if="h.safeUrl" class="es-hit" :href="h.safeUrl" target="_blank" rel="noopener noreferrer">
              <span class="es-hit-title">{{ h.title || h.url }}</span>
              <span class="es-hit-url">{{ esHost(h.url) }}</span>
            </a>
            <div v-else class="es-hit">
              <span class="es-hit-title">{{ h.title || h.url }}</span>
              <span class="es-hit-url">{{ esHost(h.url) }}</span>
            </div>
          </template>
        </div>
        <div class="probe-footnote">
          测试使用表单当前值（含未保存的修改）；Key 留空或为打码值时，按当前服务商已保存的 Key 实测，切换服务商后需重填。
          验证通过与当前保存一致时，「最近验证」时间会自动更新；服务商、地址或 Key 变更后需重新测试。
        </div>
      </template>

      <el-alert v-else type="info" :closable="false" show-icon title="尚未收到测试结果" />

      <template #footer>
        <el-button @click="esProbeDialog = false">关闭</el-button>
      </template>
    </el-dialog>

    <AiConnectionManager ref="connectionManager" v-model="connectionManagerVisible" :connections="form.connections"
      :templates="form.availableProviders" @update:dirty="syncManagerDirty"
      @saved="connectionSaved" @removed="connectionRemoved" />

    <ParamHelpDrawer
      v-model="helpVisible"
      :title="helpTitle"
      :lines="helpLines"
      :current="helpCurrent"
      :index="helpIndex"
      :total="helpTotal"
      @step="stepHelp"
    />
  </div>
</template>

<script setup>
import { ref, computed, watch, onMounted, onBeforeUnmount } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Loading, CircleCheck, Collection, FolderAdd, ArrowRight, ArrowDown, Connection, User, ChatDotRound, Search, Refresh, Check } from '@element-plus/icons-vue'
import api from '../api'
import { tokenBudget, DEFAULT_INPUT_BUDGET } from '../tokenBudget'
import { useUnsavedChanges } from '../useUnsavedChanges'
import { useParamHelp } from '../paramHelp'
import ParamHelpButton from '../components/ParamHelpButton.vue'
import ParamHelpDrawer from '../components/ParamHelpDrawer.vue'
import AiSettingField from '../components/AiSettingField.vue'
import ProviderModelPicker from '../components/ProviderModelPicker.vue'
import AiConnectionManager from '../components/AiConnectionManager.vue'
import SecretValueInput from '../components/SecretValueInput.vue'
import { normalizeAiSettings, aiSettingsError, sanitizeAiSettingsForUi, safeHttpUrl, defaultExternalSearch } from '../aiSettings'

const withExternalDefaults = normalizeAiSettings

const form = ref(withExternalDefaults({ availableProviders: [], availableCharacters: [] }))
const connectionManager = ref(null), connectionManagerVisible = ref(false), managerDirty = ref(false)
const syncManagerDirty = value => { managerDirty.value = !!value }
const connectionTesting = ref(false), connectionTestResult = ref('')
const selectedConnection = computed(() => form.value.connections.find(c => c.id === form.value.providerConnectionId))
const selectedModel = computed(() => selectedConnection.value?.models.find(m => m.id === form.value.modelName))
const connectionLabel = id => {
  if (!id) return '未绑定连接'
  return form.value.connections.find(c => c.id === id)?.name || '连接已不存在'
}
const loading = ref(false)
const saving = ref(false)
const loadError = ref(false), presetsError = ref(false), presetsLoading = ref(false)
const advancedOpen = ref([]), searchAdvancedOpen = ref([])
// 出站网络设置独立于 AI 配置保存：它是全局开关，切换后立即对后续请求生效。
const network = ref({ allowSystemProxy: false, loading: true, saving: false, loadFailed: false })
const loadNetwork = async () => {
  network.value.loading = true
  try {
    const { data } = await api.get('/config/network', { skipErrorMessage: true })
    network.value.allowSystemProxy = !!data?.allowSystemProxy
    network.value.loadFailed = false
  } catch { network.value.loadFailed = true }
  finally { network.value.loading = false }
}
const saveNetwork = async () => {
  if (network.value.loading || network.value.loadFailed || network.value.saving) return
  network.value.saving = true
  try {
    await api.put('/config/network', { allowSystemProxy: network.value.allowSystemProxy })
    ElMessage.success('网络出口设置已保存')
  } catch { /* API 层提示错误 */ }
  finally { network.value.saving = false }
}

// 配置预设：当前选中项、已保存列表与管理弹窗状态
// selectedPresetId 只表示「选择待应用」；appliedPresetId 仅在应用成功后设置，
// 取消确认不清空选择，方便直接重试。
const presets = ref([])
const selectedPresetId = ref(null)
const appliedPresetId = ref(null)
const applyingPreset = ref(false)
const savePresetDialog = ref(false)
const editPresetDialog = ref(false)
const managePresetDialog = ref(false)
const presetSaving = ref(false)
const presetForm = ref({ name: '', description: '', includeApiKey: false })
const presetEditForm = ref({ id: null, name: '', description: '', providerConnectionId: '', modelName: '' })
const presetEditOriginal = ref({ providerConnectionId: '', modelName: '' })
const defaultPromptDialog = ref(false)
const dialogStyle = { maxWidth: 'calc(100vw - 32px)' }
// 上次读取/应用/保存后的表单快照，用来判断有没有未保存修改
const baseline = ref('')
// 会话内按连接记住用户调整过的预算，避免连接 A→B→A 后被永久压小
const budgetSnapshots = new Map()
let budgetConnectionId = ''
const ready = computed(() => !!baseline.value)
const formBusy = computed(() => loading.value || !ready.value || saving.value || applyingPreset.value || presetSaving.value || connectionTesting.value)
// 应用预设/切换服务商后外搜 Key 会为空：在保存前就明确提示，避免必然被后端拒绝。
const esKeyMissing = computed(() => {
  const es = form.value.externalSearch
  return !!es?.enabled
    && es.provider !== 'searxng' && es.provider !== 'custom'
    && !String(es.apiKey || '').trim()
})
const formError = computed(() =>
  aiSettingsError(form.value)
  || (esKeyMissing.value ? '当前搜索服务商需要 API Key，填写后才能保存。' : '')
  || (!selectedConnection.value ? '请选择服务商连接；还没有连接时，点击「添加服务商」。' : '')
  || (!selectedModel.value ? '请选择该服务商连接下的模型。' : ''))
const formatTokens = value => Number.isFinite(value) ? value.toLocaleString('zh-CN') : '—'

// 只取服务端可写字段；预设接口和 PUT /ai 共用同一份契约
const configPayload = (config = form.value) => ({
  providerConnectionId: config.providerConnectionId || '',
  providerConnectionVersion: config.providerConnectionVersion || '',
  apiBaseUrl: config.apiBaseUrl || '',
  apiKey: config.providerConnectionId ? '' : config.apiKey || '',
  modelName: config.modelName || '',
  fallbackConnectionId: config.fallbackConnectionId || '',
  fallbackModelName: config.fallbackModelName || '',
  systemPrompt: config.systemPrompt || '',
  personality: config.personality || '',
  temperature: config.temperature ?? 0.7,
  maxTokens: config.maxTokens ?? 2048,
  maxContextMessages: config.maxContextMessages ?? 20,
  contextWindowTokens: config.contextWindowTokens ?? 32768,
  maxInputTokens: config.maxInputTokens ?? DEFAULT_INPUT_BUDGET,
  groupMemoryInjectionEnabled: config.groupMemoryInjectionEnabled ?? true,
  maxAttachedImages: config.maxAttachedImages ?? 3,
  webSearchEnabled: !!config.webSearchEnabled,
  webSearchEndpoint: config.webSearchEndpoint || '',
  webSearchShape: config.webSearchShape || '',
  webSearchImageMode: config.webSearchImageMode || 'auto',
  // 独立搜索服务整卡随表单一起提交（Key 打码值=不修改），预设快照继承同一字段
  externalSearch: {
    enabled: !!config.externalSearch?.enabled,
    provider: config.externalSearch?.provider || 'searxng',
    baseUrl: config.externalSearch?.baseUrl || '',
    apiKey: config.externalSearch?.apiKey || '',
    maxResults: config.externalSearch?.maxResults ?? 5,
    timeoutSeconds: config.externalSearch?.timeoutSeconds ?? 8,
    fallbackToBuiltin: !!config.externalSearch?.fallbackToBuiltin
  }
})

function toggleFallback(value) {
  if (!value) {
    form.value.fallbackConnectionId = ''
    form.value.fallbackModelName = ''
  }
}

const isDirty = computed(() =>
  !!baseline.value && JSON.stringify(configPayload()) !== baseline.value)
const budget = computed(() => tokenBudget(form.value))
watch(() => budget.value.error, error => { if (error && !advancedOpen.value.includes('capacity')) advancedOpen.value.push('capacity') })
watch(formError, error => { if (error.includes('检索') && !searchAdvancedOpen.value.includes('search-advanced')) searchAdvancedOpen.value.push('search-advanced') })
// 表单一有未保存修改，「已选中/已应用」就不再成立：清掉标记，避免「已选中=已应用」的误解
watch(isDirty, dirty => {
  if (dirty) {
    selectedPresetId.value = null
    appliedPresetId.value = null
  }
})
const confirmDiscard = useUnsavedChanges(computed(() => isDirty.value || managerDirty.value))
const reloadConfig = async () => { if (await confirmDiscard()) await load() }

const selectedPreset = computed(() =>
  presets.value.find((p) => p.id === selectedPresetId.value) || null)
const selectedPresetUnbound = computed(() =>
  !!selectedPreset.value && !selectedPreset.value.providerConnectionId)
const selectedPresetApplied = computed(() =>
  !!selectedPreset.value && appliedPresetId.value === selectedPreset.value.id)

// 保存/读取后的目标快照，用来判断「最近验证 / 已验证」结论是否还针对当前参数：
// 参数一旦偏离基线就显示「需重新检测/测试」，而不是继续显示旧验证时间。
const baselineConfig = computed(() => {
  if (!baseline.value) return null
  try { return JSON.parse(baseline.value) } catch { return null }
})
// 探测结论属于当时表单中的连接与模型，不修改服务端配置或保存基线。
const readProbeTarget = (config = form.value) => ({
  providerConnectionId: config.providerConnectionId || '',
  providerConnectionVersion: config.providerConnectionVersion || '',
  apiBaseUrl: config.apiBaseUrl || '',
  apiKey: config.providerConnectionId ? '' : config.apiKey || '',
  modelName: config.modelName || ''
})
const matchesProbeTarget = (target) =>
  Object.entries(readProbeTarget()).every(([key, value]) => target[key] === value)
const builtinProbe = ref(null)
const currentBuiltinProbe = computed(() => {
  const probe = builtinProbe.value
  return probe && matchesProbeTarget(probe.target) ? probe : null
})
const builtinProbeResult = computed(() => currentBuiltinProbe.value?.report.results?.find(row => row.shape === form.value.webSearchShape) || null)
const builtinImageCapable = computed(() => {
  const row = builtinProbeResult.value
  if (row?.status === 'verified' && ['verified', 'image_rejected'].includes(row.imageStatus)) return row.imageStatus === 'verified'
  return form.value.webSearchImageCapable ?? null
})
const builtinTextLabel = computed(() => {
  if (builtinTargetStale.value) return '参数已变更，需重新检测'
  if (!currentBuiltinProbe.value) return form.value.webSearchVerifiedAt ? '文字已验证' : '文字联网待验证'
  if (!builtinProbeResult.value) return '本次报告未含该策略'
  const status = builtinProbeResult.value.status
  return status === 'verified' ? '文字已验证' : `文字联网${verdictLabel(status)}`
})
const builtinTargetStale = computed(() => {
  const b = baselineConfig.value
  if (!b) return false
  if (currentBuiltinProbe.value) return false
  return !matchesProbeTarget(readProbeTarget(b))
})
const esTargetStale = computed(() => {
  const b = baselineConfig.value
  if (!b?.externalSearch) return false
  const es = form.value.externalSearch || {}
  return es.provider !== b.externalSearch.provider
    || String(es.baseUrl || '') !== String(b.externalSearch.baseUrl || '')
    || String(es.apiKey || '') !== String(b.externalSearch.apiKey || '')
})

// 联网搜索探测：流式逐项进度；全部完成后展示报告，可对已验证形状“选用”
const probing = ref(false)
const probeDialog = ref(false)
const probeReport = ref(null)
const probePhase = ref('running') // running | done
const probeProgress = ref([])
const probeTarget = ref(null)
let probeAbort = null
const verifiedCount = computed(() => (probeReport.value?.results || []).filter((r) => r.status === 'verified').length)
const noEvidenceCount = computed(() => (probeReport.value?.results || []).filter((r) => r.status === 'no_evidence').length)
const probeTargetChanged = computed(() => !!probeTarget.value && !matchesProbeTarget(probeTarget.value))
const canSuggestExternalSearch = computed(() => !probeTargetChanged.value && !verifiedCount.value
  && probeReport.value?.results?.some(row => ['no_evidence', 'no_native_endpoint', 'rejected', 'invalid_response'].includes(row.status)))
const canRunFullProbe = computed(() => probePhase.value === 'done' && !probeTargetChanged.value
  && probeTarget.value?.stopOnVerified && verifiedCount.value > 0
  && probeReport.value?.results?.some(row => row.status === 'not_tested'))
const verdictLabel = (s) => ({
  verified: '已验证', no_evidence: '证据不足', rejected: '被上游拒绝',
  auth_failed: '鉴权失败', unreachable: '不可达', upstream_error: '上游错误',
  no_native_endpoint: '接口不可用', not_tested: '未测', timeout: '超时',
  rate_limited: '限流或额度不足', quota_exceeded: '额度不足', invalid_response: '无效响应'
}[s] || s)
const verdictType = (s) => ({
  verified: 'success', no_evidence: 'warning', rejected: 'info',
  auth_failed: 'danger', unreachable: 'danger', upstream_error: 'danger',
  no_native_endpoint: 'info', timeout: 'warning', invalid_response: 'warning',
  rate_limited: 'warning', quota_exceeded: 'warning'
}[s] || 'info')
const evidenceLabel = (e) => e === 'grounding_metadata' ? '上游检索证据' : e
const imageVerdictLabel = (s) => ({
  image_rejected: '图文请求被拒', image_unconfirmed: '图片未确认'
}[s] || verdictLabel(s))
const imageVerdictType = (s) => ['image_rejected', 'image_unconfirmed'].includes(s) ? 'warning' : verdictType(s)
const shapeLabel = (s) => ({
  enable_search: 'enable_search（通义/百炼）',
  web_search_tool: 'web_search 工具（智谱）',
  deepseek_web_search: 'DeepSeek 原生联网搜索',
  google_search_tool: 'google_search 函数工具',
  web_search_options: 'web_search_options',
  builtin_web_search: '内联 google_search',
  responses_web_search: 'Responses 网页搜索',
  gemini_native: 'Gemini 原生 google_search'
}[s] || s)
// 管理表格空间有限，只展示形状标识，完整说明留给探测报告
const shapeShortLabel = (s) => ({
  enable_search: 'enable_search',
  web_search_tool: 'web_search',
  deepseek_web_search: 'DeepSeek 原生',
  google_search_tool: 'google_search',
  web_search_options: 'web_search_options',
  builtin_web_search: '内联搜索',
  responses_web_search: 'Responses',
  gemini_native: 'Gemini 原生'
}[s] || s)
const fmt = (s) => (s ? new Date(s + (s.endsWith('Z') ? '' : 'Z')).toLocaleString('zh-CN', { hour12: false }) : '-')

const handleProbeEvent = (ev, target = readProbeTarget()) => {
  if (ev.type === 'start') {
    probeProgress.value = (ev.cases || []).map((c) => ({ ...c, done: false, status: '' }))
    return
  }
  if (ev.type === 'case' && ev.result) {
    const item = probeProgress.value.find((i) => i.shape === ev.result.shape)
    if (item) {
      item.done = true
      item.status = ev.result.status
    } else {
      probeProgress.value.push({ ...ev.result, done: true })
    }
    return
  }
  if (ev.type === 'done') {
    probeReport.value = ev.report
    builtinProbe.value = { target, report: ev.report }
    probePhase.value = 'done'
    return
  }
  if (ev.type === 'error') {
    probeReport.value = {
      reachable: ev.reachable ?? false,
      authFailed: ev.authFailed ?? false,
      error: ev.error,
      results: []
    }
    probePhase.value = 'done'
  }
}

const probeWebSearch = async (fullScan = false) => {
  if (!form.value.apiBaseUrl || !form.value.modelName) {
    ElMessage.warning('探测前先填写 API 地址与模型名')
    return
  }
  probeAbort?.abort()
  const aborter = new AbortController()
  const target = {
    ...readProbeTarget(),
    preferredShape: form.value.webSearchShape,
    stopOnVerified: !fullScan
  }
  probeAbort = aborter
  probeTarget.value = target
  probing.value = true
  probeDialog.value = true
  probeReport.value = null
  probeProgress.value = []
  probePhase.value = 'running'

  try {
    const res = await fetch('/api/config/ai/probe-websearch/stream', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Mutter-Request': '1' },
      body: JSON.stringify(target),
      credentials: 'same-origin',
      signal: aborter.signal
    })
    if (res.status === 401) {
      location.href = `/login.html?return=${encodeURIComponent(location.pathname + location.hash)}`
      return
    }
    if (!res.ok) {
      const details = await res.json().catch(() => null)
      throw new Error(details?.error || `HTTP ${res.status}`)
    }
    if (!res.body) throw new Error('当前浏览器不支持流式响应')

    const reader = res.body.getReader()
    const decoder = new TextDecoder()
    let buffer = ''
    while (true) {
      const { value, done } = await reader.read()
      if (probeAbort !== aborter) return
      if (done) break
      buffer += decoder.decode(value, { stream: true })
      let idx
      while ((idx = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, idx).trim()
        buffer = buffer.slice(idx + 1)
        if (line) handleProbeEvent(JSON.parse(line), target)
      }
    }
    buffer += decoder.decode()
    if (buffer.trim()) handleProbeEvent(JSON.parse(buffer.trim()), target)
    if (probePhase.value === 'running') {
      probeReport.value = { reachable: false, error: '探测流意外结束，未收到完整报告', results: [] }
      probePhase.value = 'done'
    }
  } catch (err) {
    if (err.name === 'AbortError' || probeAbort !== aborter) return
    probeReport.value = { reachable: false, error: `探测请求失败：${err.message || err}`, results: [] }
    probePhase.value = 'done'
  } finally {
    if (probeAbort === aborter) {
      probeAbort = null
      probing.value = false
    }
  }
}

const cancelProbe = () => {
  probeAbort?.abort()
  probeAbort = null
  probing.value = false
}

const applyProbe = async (row) => {
  if (row.status !== 'verified' || probeTargetChanged.value || formBusy.value) return
  // 先记住旧值：保存失败时回滚，按钮恢复「选用」，避免「已选用」假象（实际未保存）
  const previous = {
    endpoint: form.value.webSearchEndpoint,
    shape: form.value.webSearchShape,
    enabled: form.value.webSearchEnabled
  }
  form.value.webSearchEndpoint = row.endpoint || (row.shape === 'gemini_native' ? 'gemini' : 'openai')
  form.value.webSearchShape = row.shape
  // 只打开联网总开关，不改 externalSearch.enabled：选用内建策略不应顺带关闭独立搜索
  form.value.webSearchEnabled = true
  const imageNote = row.imageStatus === 'verified'
    ? '，带图联网已验证'
    : row.imageStatus === 'image_rejected'
      ? '，带图请求被上游拒绝'
      : '，带图联网待确认'
  let ok = false
  try {
    ok = await save(`已选用「${shapeLabel(row.shape)}」${imageNote}；联网搜索已开启`)
  } catch { ok = false }
  if (!ok) {
    form.value.webSearchEndpoint = previous.endpoint
    form.value.webSearchShape = previous.shape
    form.value.webSearchEnabled = previous.enabled
    ElMessage.error('保存失败，已回退本次选用的搜索策略')
    return
  }
  if (form.value.externalSearch?.enabled) {
    ElMessage.info('独立搜索服务优先：内建策略仅在关闭独立搜索或开启失败兜底时生效')
  }
}

onBeforeUnmount(cancelProbe)

// ── 独立搜索服务（预检索注入）───────────────────────────────────────────────
// 服务商白名单与后端 ExternalSearchConfig.ProviderIds 一致；placeholder 对齐各官方端点
const ES_PROVIDERS = [
  { id: 'searxng', name: 'SearXNG（自建，免 Key）' },
  { id: 'tavily', name: 'Tavily' },
  { id: 'bocha', name: '博查 Bocha' },
  { id: 'brave', name: 'Brave Search' },
  { id: 'deepseek', name: 'DeepSeek 搜索' },
  { id: 'custom', name: '自定义（JSON API）' }
]
const esProviderName = (id) => ES_PROVIDERS.find((p) => p.id === id)?.name || id
// 与后端 ExternalSearchConfig.RequiresBaseUrl 保持一致；Key 的必填判断由后端按 provider 归属给出
const esNeedsBaseUrl = (id) => id === 'searxng' || id === 'custom'
const esBaseUrlPlaceholder = computed(() => ({
  searxng: 'https://searx.example.com（实例根地址）',
  tavily: '留空 = 官方端点 https://api.tavily.com',
  bocha: '留空 = 官方端点 https://api.bochaai.com/v1/web-search',
  brave: '留空 = 官方端点 https://api.search.brave.com/res/v1/web/search',
  deepseek: '留空 = 官方端点 https://api.deepseek.com/v1/tools/search',
  custom: '必填：完整搜索端点，如 https://api.example.com/search'
}[form.value.externalSearch?.provider] || ''))
const esApiKeyPlaceholder = computed(() => ({
  searxng: 'SearXNG 免 Key',
  custom: '选填；填写后以 Bearer 发送'
}[form.value.externalSearch?.provider] || '留空或保持打码值表示不修改'))
const esProviderHint = computed(() => ({
  searxng: '免 Key。填写实例根地址即可；实例需在 settings.yml 的 search.formats 中启用 json 输出。',
  tavily: 'Key 必填；服务地址留空使用官方端点，也可指向自建网关。',
  bocha: 'Key 必填；服务地址留空使用官方端点。',
  brave: 'Key 必填；服务地址留空使用官方端点。',
  deepseek: '需 DeepSeek API Key。支持网页搜索、以文搜图和以图搜图。明确要求搜图或带图使用 /search 时，会将首张可用图片发送给搜索服务。',
  custom: '按固定契约接入：POST JSON {query,count}，返回 results[]（title/url/snippet）；Key 选填，填了则以 Bearer 发送。'
}[form.value.externalSearch?.provider] || ''))

// Key 与地址是服务商专属的：切换服务商后清空，避免旧服务商的打码 Key/网关地址
// 被沿用发给新服务商（后端也会按 provider 归属拒绝解析旧 Key/旧网关）
const onSearchProviderChange = () => {
  const es = form.value.externalSearch
  if (!es) return
  es.apiKey = ''
  es.baseUrl = ''
  searchKeyVersion.value++
  ElMessage.info('已切换搜索服务商，请重新填写该服务商的 Key 与地址')
}

const searchKeyInput = ref(null), searchKeyVersion = ref(0)
const savedSearchTarget = ref('')
const searchTarget = computed(() => `${form.value.externalSearch.provider}:${form.value.externalSearch.baseUrl}`)
const revealSearchKey = async () => {
  if (searchTarget.value !== savedSearchTarget.value)
    throw new Error('搜索服务商或地址已变更，请先保存新配置再查看')
  const { data } = await api.post('/config/ai/reveal-search-key', {}, { skipErrorMessage: true })
  return data?.value
}

const esVerdictLabel = (v) => ({
  verified: '验证通过', no_results: '连通但 0 条结果', auth_failed: '鉴权失败', failed: '测试失败'
}[v] || v)
const esVerdictType = (v) => ({
  verified: 'success', no_results: 'warning', auth_failed: 'danger', failed: 'danger'
}[v] || 'info')
const esHost = (u) => { try { return new URL(u).host } catch { return u } }
// 检索结果链接的 http/https 白名单：非 http(s) 的命中（畸形/恶意数据）降级为纯文本，不生成 <a href>
watch(() => form.value.externalSearch.enabled, value => { if (!value) searchKeyInput.value?.hide() })
const esHits = computed(() =>
  (esProbeResult.value?.hits || []).map((h) => ({ ...h, safeUrl: safeHttpUrl(h.url) })))

// 独立搜索测试：不落库、不依赖保存，直接测表单当前值（Key 打码值由后端按已存 Key 解析）
const esProbing = ref(false)
const esProbeDialog = ref(false)
const esProbeResult = ref(null)
const esProbeError = ref('')
let esProbeAbort = null

const probeExternalSearch = async () => {
  const es = form.value.externalSearch || defaultExternalSearch()
  // 与后端校验同判据的前置检查：只拦地址必填项。
  // Key 允许留空/打码：同一服务商时后端按已保存的 Key 实测；换了服务商则由后端判定并提示重填。
  const baseUrl = String(es.baseUrl ?? '').trim()
  const apiKey = String(es.apiKey ?? '').trim()
  if (esNeedsBaseUrl(es.provider) && !baseUrl) {
    ElMessage.warning(es.provider === 'custom' ? '自定义通道需要填写服务地址' : 'SearXNG 需要填写实例地址')
    return
  }
  esProbeAbort?.abort()
  const aborter = new AbortController()
  esProbeAbort = aborter
  esProbing.value = true
  esProbeDialog.value = true
  esProbeResult.value = null
  esProbeError.value = ''
  try {
    const { data } = await api.post('/config/ai/probe-search', {
      enabled: true,
      provider: es.provider,
      baseUrl,
      apiKey,
      maxResults: es.maxResults,
      timeoutSeconds: es.timeoutSeconds,
      fallbackToBuiltin: false
    }, { signal: aborter.signal, timeout: 45000 })
    esProbeResult.value = data
    if (data?.verdict === 'verified') await refreshExternalStatus()
  } catch (err) {
    if (err.name === 'AbortError' || err.code === 'ERR_CANCELED') return
    esProbeError.value = err.response?.data?.error || err.message || '测试请求失败'
  } finally {
    if (esProbeAbort === aborter) {
      esProbeAbort = null
      esProbing.value = false
    }
  }
}

const cancelEsProbe = () => {
  esProbeAbort?.abort()
  esProbeAbort = null
  esProbing.value = false
}

// verified 后只回读验证时间，不整表刷新，避免覆盖未保存的表单修改
const refreshExternalStatus = async () => {
  try {
    const { data } = await api.get('/config/ai')
    form.value.externalSearchStatus = data?.externalSearchStatus || { verifiedAt: null }
  } catch { /* 状态刷新失败不影响测试结论 */ }
}

onBeforeUnmount(cancelEsProbe)

// 人设管理状态
const manageDialog = ref(false)
const editDialog = ref(false)
const charForm = ref(null)
const charReadonly = ref(false)
const editing = ref(false)
const charSaving = ref(false)

const editTitle = computed(() => {
  if (charReadonly.value) return '查看内置人设'
  return editing.value ? `编辑人设：${charForm.value?.name}` : '新增自定义人设'
})

const HELP_ORDER = [
  'configPreset', 'personality', 'temperature', 'systemPrompt',
  'maxTokens', 'maxContextMessages', 'maxAttachedImages', 'groupMemoryInjectionEnabled', 'contextWindowTokens', 'maxInputTokens',
  'webSearchEnabled', 'webSearchImageMode',
  'externalSearchEnabled', 'externalSearchProvider', 'externalSearchBaseUrl', 'externalSearchApiKey',
  'externalSearchLimits', 'externalSearchFallback', 'externalSearchTest'
]

const HELP = {
  configPreset: {
    title: '配置预设',
    value: () => selectedPreset.value?.name || '未选择',
    lines: [
      '把当前整套 AI 配置保存成快照，之后可以一键切换。',
      '预设保存服务商与模型引用，以及人设、提示词、参数和联网设置。',
      '主模型 Key 由服务商连接统一管理；独立搜索服务的 Key 不进入预设。',
      '「保存为预设」保存的是当前表单，包括还没点「保存配置」的修改。',
      '应用预设会立即覆盖并保存当前配置；之后对表单的修改不会自动同步回预设。'
    ]
  },
  personality: {
    title: '人设',
    value: (f) => (f.availableCharacters || []).find((c) => c.name === f.personality)?.displayName || '未指定',
    lines: [
      '全局人设，作用于 @ 回复与私聊。',
      '「群管理」里为单个群指定的人设优先级更高。',
      '内置人设只能查看，自定义人设可以增删改。'
    ]
  },
  systemPrompt: {
    title: '系统提示词',
    value: (f) => (f.systemPrompt ? `${f.systemPrompt.length} 字` : '内置默认'),
    lines: [
      '留空则使用内置默认提示词，可点下方「查看内置默认提示词」看全文。',
      '「群管理」里的「群专属提示词」会整段替换掉这里的全局提示词，是替换不是追加。'
    ]
  },
  temperature: {
    title: 'Temperature',
    value: (f) => `${f.temperature ?? '-'}`,
    lines: [
      '越高越随机，越低越守着说。',
      '默认 0.7；想让它稳一点就调到 0.3 上下。'
    ]
  },
  maxTokens: {
    title: '回复输出上限',
    value: (f) => `${f.maxTokens}`,
    lines: [
      '单次回复的输出上限，默认 2048。',
      '与「择机发言」的「判定输出上限」互不影响，各管各的。'
    ]
  },
  contextWindowTokens: {
    title: '模型上下文容量',
    value: (f) => `${f.contextWindowTokens ?? 32768}`,
    lines: ['按服务商公布的模型上下文容量填写，默认 32768。', '输入、输出和安全余量共同占用这段容量；切换模型时请核对。']
  },
  maxInputTokens: {
    title: '输入预算',
    value: (f) => `${f.maxInputTokens ?? DEFAULT_INPUT_BUDGET}`,
    lines: [`历史、当前消息、系统提示与图片共用的本地输入预算，新配置默认 ${DEFAULT_INPUT_BUDGET}，已有配置保持原值。`, '文本和图片使用保守估算，并额外预留输出和安全余量；超过预算时先裁掉旧历史。', '当前消息或附件本身过大时会提示缩短内容，不会静默删掉当前问题。']
  },
  groupMemoryInjectionEnabled: {
    title: '群记忆用于回复',
    value: (f) => f.groupMemoryInjectionEnabled ? '开启' : '关闭',
    lines: ['普通 @ 回复使用管理员维护的群记忆，避免主动说话与被询问时记忆不一致。', '本群设置为关闭时不注入；择机发言仍受它自己的全局开关控制。']
  },
  maxContextMessages: {
    title: '上下文条数',
    value: (f) => `${f.maxContextMessages} 条`,
    lines: [
      '@ 回复与私聊带多少条历史消息，默认 20。',
      '「择机发言」有自己的「背景历史条数」，不受这里影响。'
    ]
  },
  maxAttachedImages: {
    title: '附图张数',
    value: (f) => (f.maxAttachedImages > 0 ? `${f.maxAttachedImages} 张` : '不看图'),
    lines: [
      '@ 回复与私聊最多带几张图，取消息里最靠前的几张；0 = 不看图。',
      '表情包和动图不会附给模型（GIF 会把请求打成 500），实际附上的可能少于这个数。',
      '「择机发言」有自己的「附图张数」，在那边单独设置。'
    ]
  },
  webSearchEnabled: {
    title: '联网搜索',
    value: (f) => (f.webSearchEnabled ? '开启' : '关闭'),
    lines: [
      '打开后，@ 回复与私聊可以先联网检索再回答。',
      '优先检索通道选「独立搜索服务」时，填写搜索参数，再点「测试搜索」检查连接。',
      '选「模型内建搜索」时，先点「检测联网搜索」，在报告里选用已验证的策略；未选用时按 API 地址推断。',
      '直连 DeepSeek 时，Flash 使用原生联网工具，V4 Pro 使用 Responses 网页搜索。',
      '内建通道需要服务商支持；检索会增加等待时间与调用费用。'
    ]
  },
  webSearchImageMode: {
    title: '带图时联网',
    value: (f) => ({
      auto: '跟随能力', two_stage: '确保联网', off: '关闭'
    }[f.webSearchImageMode] || '跟随能力'),
    lines: [
      '服务商支持“图片 + 搜索”同请求时，会一次完成。',
      '跟随能力：单次不支持时本次只回答不检索，回复速度不变。',
      '确保联网：单次不支持时先看图生成检索词再联网回答，多一次调用、慢 2~5 秒。',
      '关闭：带图消息一律不检索。',
      '表情包和动图仍不会附图。'
    ]
  },
  externalSearchEnabled: {
    title: '独立搜索服务',
    value: (f) => (f.externalSearch?.enabled ? '开启' : '关闭'),
    lines: [
      '由本程序先检索、再把结果作为资料注入对话（预检索注入），不依赖模型服务商支持搜索。',
      '适合中转站与不带内建搜索的模型，在「优先检索通道」中选择。',
      '总开关仍是「联网搜索」：两者同时开启才会真正联网检索。',
      '配置默认关闭，保存后才会生效。'
    ]
  },
  externalSearchProvider: {
    title: '搜索服务商',
    value: (f) => ({
      searxng: 'SearXNG', tavily: 'Tavily', bocha: '博查 Bocha', brave: 'Brave Search',
      deepseek: 'DeepSeek 搜索', custom: '自定义（JSON API）'
    }[f.externalSearch?.provider] || '未选择'),
    lines: [
      'SearXNG：自建元搜索引擎，免 Key，需一个开了 JSON format 的实例。',
      'Tavily / 博查 / Brave / DeepSeek：商用搜索 API，Key 必填，服务地址可留空用官方端点。',
      'DeepSeek 可用「找一张熊猫图片」搜图。附图说「以图搜图」或使用 /search 可查相似图片，支持补充文字。关闭「带图时联网」即可停用以图搜图。',
      '自定义：填完整搜索端点，按固定 JSON 契约（POST {query,count} → results[]）接入；Key 选填。',
      'Key 与地址是服务商专属的：切换服务商后两者都会清空，需重新填写并重新「测试搜索」。'
    ]
  },
  externalSearchBaseUrl: {
    title: '服务地址',
    value: (f) => f.externalSearch?.baseUrl || '未填写',
    lines: [
      'SearXNG 必填：实例根地址（不含 /search 路径），例如 https://searx.example.com。',
      '实例需在 settings.yml 的 search.formats 中加上 json，否则测试会提示未开启 JSON 输出。',
      '自定义通道必填：完整搜索端点；客户端按 POST JSON 契约请求。',
      '其余服务商留空即用官方默认端点；填了则指向自建网关，必须是 http/https 开头的完整 URL。'
    ]
  },
  externalSearchApiKey: {
    title: '搜索服务 API Key',
    value: (f) => {
      const provider = f.externalSearch?.provider
      if (provider === 'searxng') return '免 Key'
      if (provider === 'custom') return f.externalSearch?.apiKey ? '已配置（选填）' : '未填写（选填）'
      return f.externalSearch?.apiKey ? '已配置' : '未配置'
    },
    lines: [
      'SearXNG 免 Key，输入框禁用。',
      'Tavily / 博查 / Brave / DeepSeek 必填；自定义通道选填，填了则以 Bearer 发送。',
      '只存在本机数据库，普通读取不回显明文；点击小眼睛可按需查看已保存值，收起后恢复掩码。',
      'Key 是服务商专属的：切换服务商后不会带过去，必须重新填写。',
      '同一服务商下，留空或保持打码值表示不修改；填新值会直接覆盖。'
    ]
  },
  externalSearchLimits: {
    title: '检索参数',
    value: (f) => `${f.externalSearch?.maxResults ?? 5} 条 / ${f.externalSearch?.timeoutSeconds ?? 8} 秒`,
    lines: [
      '结果条数：单次检索最多取回并注入多少条，1~10。',
      '超时：单次检索的最长等待秒数，1~30；超时按失败处理。',
      '条数越多资料越全，但占用更多上下文、回复更慢。'
    ]
  },
  externalSearchFallback: {
    title: '失败兜底内建通道',
    value: (f) => (f.externalSearch?.fallbackToBuiltin ? '开启' : '关闭'),
    lines: [
      '外搜失败（超时、5xx、鉴权等）时，回退到服务商内建联网通道再试一次。',
      '默认关闭：失败就按没有联网资料回答，回复速度不受影响。',
      '0 条结果视为无资料，不会触发内建检索，避免同一条消息双份检索费用。',
      '只在上方「联网搜索」也可用时才有兜底效果。'
    ]
  },
  externalSearchTest: {
    title: '测试搜索',
    value: () => '用表单当前值实测',
    lines: [
      '直接用表单当前值（含未保存的修改）真实检索一次，不需要先保存。',
      'Key 留空或为打码值时，按当前服务商已保存的 Key 实测；切换服务商后需重填，不会沿用旧 Key。',
      '不会保存任何配置。',
      '验证通过与当前保存一致时，「最近验证」时间会自动更新。',
      '服务商、服务地址或 Key 变更后，旧验证作废，需要重新测试。'
    ]
  }
}

const {
  visible: helpVisible, index: helpIndex, total: helpTotal, title: helpTitle,
  lines: helpLines, current: helpCurrent, label: helpLabel, open: openHelp, step: stepHelp
} = useParamHelp(HELP, HELP_ORDER, () => form.value)
watch(() => helpVisible.value, value => { if (!value) searchKeyInput.value?.hide() })

// 套用服务端配置。结构无效（如 `{}`、缺少可选字段列表）时返回 null 且不建立 baseline，
// 避免空表单覆盖服务器配置；成功时返回 sanitize 是否收敛过（越界旧值被按界面范围显示）。
const ingestConfig = (data) => {
  if (!data || typeof data !== 'object'
    || !Array.isArray(data.availableProviders) || !Array.isArray(data.availableCharacters)) return null
  searchKeyInput.value?.hide()
  searchKeyVersion.value++
  const next = withExternalDefaults(data)
  const savedPayload = JSON.stringify(configPayload(next))
  const converged = sanitizeAiSettingsForUi(next)
  form.value = next
  savedSearchTarget.value = searchTarget.value
  // 新读入的配置代表该连接的最新基线，避免把旧连接的预算记到新连接名下；
  // 旧快照也可能来自预设应用/重载之前的表单状态，继续保留会在切回时覆盖新基线。
  budgetSnapshots.clear()
  budgetConnectionId = next.providerConnectionId || ''
  // 界面收敛后的值属于待确认草稿，基线仍是服务器实际保存的值。
  baseline.value = savedPayload
  return converged
}

const load = async () => {
  loading.value = true
  try {
    const { data } = await api.get('/config/ai')
    const converged = ingestConfig(data)
    if (converged == null) throw new Error('配置响应缺少可用字段，已按读取失败处理')
    // 重新读取后原先选中的预设不再可信，选择与应用标记一并清空
    selectedPresetId.value = null
    appliedPresetId.value = null
    loadError.value = false
    if (converged) ElMessage.info('部分参数已按界面精度或范围调整，确认并保存后生效')
  } catch {
    loadError.value = true
    // API 层提示错误；读取失败时保留当前草稿，不开放空表单覆盖服务器配置。
  } finally { loading.value = false }
}

const loadPresets = async () => {
  presetsLoading.value = true
  try {
    const { data } = await api.get('/config/ai/presets')
    if (!Array.isArray(data)) throw new Error('预设列表格式异常')
    presets.value = data
    presetsError.value = false
  } catch { presetsError.value = true }
  finally { presetsLoading.value = false }
}

const openSavePreset = (fromManage = false) => {
  if (formBusy.value || formError.value) return
  if (fromManage) managePresetDialog.value = false
  presetForm.value = { name: '', description: '', includeApiKey: false }
  savePresetDialog.value = true
}

const savePreset = async () => {
  if (formBusy.value || formError.value) return
  const name = presetForm.value.name.trim()
  if (!name) {
    ElMessage.warning('预设名称不能为空')
    return
  }
  presetSaving.value = true
  try {
    const { data } = await api.post('/config/ai/presets', {
      name,
      description: presetForm.value.description.trim(),
      includeApiKey: presetForm.value.includeApiKey,
      config: configPayload()
    })
    savePresetDialog.value = false
    await loadPresets()
    if (data?.id) selectedPresetId.value = data.id
    ElMessage.success(`已保存预设「${data?.name || name}」`)
  } catch { /* 请求失败时保留预设表单。 */ }
  finally { presetSaving.value = false }
}

const openManagePresets = async () => {
  await loadPresets()
  managePresetDialog.value = true
}

const openPresetMeta = (row) => {
  // 损坏的预设没有可信快照：允许改连接/模型只会把坏数据洗成另一份错误配置
  if (!row.isValid) {
    ElMessage.error('预设数据损坏，无法编辑')
    return
  }
  presetEditForm.value = { id: row.id, name: row.name, description: row.description || '', providerConnectionId: row.providerConnectionId || '', modelName: row.modelName || '' }
  presetEditOriginal.value = { providerConnectionId: row.providerConnectionId || '', modelName: row.modelName || '' }
  editPresetDialog.value = true
}

const savePresetMeta = async () => {
  const name = presetEditForm.value.name.trim()
  if (!name) {
    ElMessage.warning('预设名称不能为空')
    return
  }
  presetSaving.value = true
  try {
    let config
    if (presetEditForm.value.providerConnectionId !== presetEditOriginal.value.providerConnectionId
      || presetEditForm.value.modelName !== presetEditOriginal.value.modelName) {
      const { data } = await api.get(`/config/ai/presets/${presetEditForm.value.id}`)
      // 连接/模型变了，旧策略的“已验证”不再成立；不清空会在跨协议时 400，
      // 同协议时也会留下假的可用结论。字段名对齐后端 AiPresetConfigDto / ToPresetConfig。
      config = {
        ...data.config,
        providerConnectionId: presetEditForm.value.providerConnectionId,
        modelName: presetEditForm.value.modelName,
        apiKey: '',
        webSearchEndpoint: '',
        webSearchShape: ''
      }
      // 只读验证字段不在预设 DTO 契约内；若旧响应带回也一并移除，避免写入伪结论
      for (const key of ['webSearchVerifiedAt', 'webSearchImageCapable', 'webSearchImageVerifiedAt']) delete config[key]
    }
    await api.put(`/config/ai/presets/${presetEditForm.value.id}`, {
      name,
      description: presetEditForm.value.description.trim(),
      ...(config ? { config, includeApiKey: false } : {})
    })
    editPresetDialog.value = false
    await loadPresets()
    ElMessage.success('预设已更新')
  } catch { /* API 层提示错误，保留名称与备注。 */ }
  finally { presetSaving.value = false }
}

const overwritePreset = async (row) => {
  if (formBusy.value || formError.value) return
  const lines = [`将用当前表单内容覆盖预设「${row.name}」的配置快照。`]
  if (isDirty.value) lines.push('当前表单有未保存修改，会一并保存进预设。')
  lines.push('主模型密钥由所选服务商连接统一管理。')
  try {
    await ElMessageBox.confirm(lines.join(''), '覆盖预设', {
      type: 'warning', confirmButtonText: '覆盖', cancelButtonText: '取消'
    })
  } catch {
    return
  }

  presetSaving.value = true
  try {
    await api.put(`/config/ai/presets/${row.id}`, {
      name: row.name,
      description: row.description,
      includeApiKey: false,
      config: configPayload()
    })
    await loadPresets()
    ElMessage.success(`预设「${row.name}」已更新`)
  } catch { /* API 层提示错误，保留当前草稿。 */ }
  finally { presetSaving.value = false }
}

const duplicatePreset = async (row) => {
  if (formBusy.value) return
  presetSaving.value = true
  try {
    const { data } = await api.post(`/config/ai/presets/${row.id}/duplicate`)
    await loadPresets()
    ElMessage.success(`已复制为「${data?.name || '副本'}」`)
  } catch { /* API 层提示错误。 */ }
  finally { presetSaving.value = false }
}

const removePreset = async (row) => {
  if (formBusy.value) return
  try {
    await ElMessageBox.confirm(`删除预设「${row.name}」？当前生效配置不受影响。`, '删除预设', { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' })
  } catch { return }
  presetSaving.value = true
  try {
    await api.delete(`/config/ai/presets/${row.id}`)
    if (selectedPresetId.value === row.id) selectedPresetId.value = null
    await loadPresets()
    ElMessage.success('预设已删除')
  } catch { /* API 层提示错误。 */ }
  finally { presetSaving.value = false }
}

const presetCommand = (command, row) => {
  if (command === 'rename') openPresetMeta(row)
  else if (command === 'overwrite') overwritePreset(row)
  else if (command === 'duplicate') duplicatePreset(row)
  else if (command === 'remove') removePreset(row)
}

const applyPresetById = async (id, fromManage = false) => {
  if (formBusy.value) return
  const p = presets.value.find((x) => x.id === id)
  if (!p) {
    ElMessage.error('预设已不存在，请刷新预设列表')
    selectedPresetId.value = null
    appliedPresetId.value = null
    await loadPresets()
    return
  }
  if (!p.isValid) {
    ElMessage.error('预设数据损坏，无法应用')
    return
  }

  const lines = [`应用预设「${p.name}」会覆盖当前表单并立即保存。`]
  if (isDirty.value) lines.push('当前表单有未保存修改，这些修改会丢失。')
  if (!p.providerConnectionId) {
    ElMessage.warning('该预设需要绑定服务商连接，请在预设库中编辑并选择连接与模型')
    return
  }
  if (p.personalityMissing) lines.push(`人设「${p.personality}」已不存在，应用后会按自由文本处理。`)
  // 预设不含搜索 Key：目标服务商/地址与当前不同时，应用后必须重填
  if (p.externalSearchEnabled) {
    const es = form.value.externalSearch || {}
    const sameTarget = es.provider === p.externalSearchProvider
      && String(es.baseUrl || '').replace(/\/+$/, '') === String(p.externalSearchBaseUrl || '').replace(/\/+$/, '')
    if (!sameTarget) lines.push(`该预设使用 ${esProviderName(p.externalSearchProvider)} 搜索服务，应用后需重新填写搜索 Key。`)
  }
  try {
    await ElMessageBox.confirm(lines.join(''), '应用预设', {
      type: 'warning', confirmButtonText: '应用并保存', cancelButtonText: '取消'
    })
  } catch {
    return // 保留选中项，用户可直接重试
  }

  applyingPreset.value = true
  try {
    const { data } = await api.post(`/config/ai/presets/${id}/apply`)
    const converged = ingestConfig(data)
    if (converged == null) {
      // 配置已在服务端生效，但响应异常：置顶横幅提示重新读取
      loadError.value = true
      ElMessage.warning('预设已应用，但读取最新配置失败，请重新读取')
      return
    }
    selectedPresetId.value = id
    appliedPresetId.value = id
    // 成功应用预设同样是一条可靠的配置来源，清除「暂时无法读取配置」横幅
    loadError.value = false
    if (fromManage) managePresetDialog.value = false
    ElMessage.success(`已应用预设「${p.name}」`)
    if (converged) ElMessage.info('部分参数已按界面精度或范围调整，确认并保存后生效')
  } catch { /* API 层提示错误，应用失败时保留当前草稿。 */ }
  finally { applyingPreset.value = false }
}

const applySelectedPreset = () => {
  if (selectedPresetId.value) applyPresetById(selectedPresetId.value)
}

// 切换连接前把当前预算记到原连接名下；切回时恢复，避免 A→B→A 后 A 的预算被 B 的上限永久压小。
const captureBudgetSnapshot = () => {
  if (!budgetConnectionId) return
  budgetSnapshots.set(budgetConnectionId, {
    contextWindowTokens: form.value.contextWindowTokens,
    maxTokens: form.value.maxTokens,
    maxInputTokens: form.value.maxInputTokens
  })
}
const connectionChanged = ({ connection, model }) => {
  if (!connection) return
  const switched = connection.id !== budgetConnectionId
  if (switched) captureBudgetSnapshot()
  form.value.providerConnectionVersion = connection.revision || ''
  form.value.apiBaseUrl = connection.apiBaseUrl
  form.value.apiKey = connection.apiKey || ''
  form.value.webSearchEndpoint = ''
  form.value.webSearchShape = ''
  form.value.webSearchVerifiedAt = null
  form.value.webSearchImageCapable = null
  form.value.webSearchImageVerifiedAt = null
  connectionTestResult.value = ''
  if (switched) {
    budgetConnectionId = connection.id
    const snapshot = budgetSnapshots.get(connection.id)
    if (snapshot) {
      form.value.contextWindowTokens = snapshot.contextWindowTokens
      form.value.maxTokens = snapshot.maxTokens
      form.value.maxInputTokens = snapshot.maxInputTokens
    }
  }
  let adjusted = false
  if (model?.contextWindowTokens && form.value.contextWindowTokens > model.contextWindowTokens) {
    form.value.contextWindowTokens = model.contextWindowTokens; adjusted = true
  }
  const output = Math.min(model?.maxOutputTokens || 32768, form.value.contextWindowTokens - 1536)
  if (form.value.maxTokens > output) { form.value.maxTokens = output; adjusted = true }
  if (form.value.maxInputTokens > form.value.contextWindowTokens - form.value.maxTokens - 1024) {
    form.value.maxInputTokens = form.value.contextWindowTokens - form.value.maxTokens - 1024; adjusted = true
  }
  if (adjusted) ElMessage.info('部分参数已按新模型的已知上限调整，请确认后保存')
}

const connectionSaved = async connection => {
  const connectionRevisionChanged = form.value.connections.find(c => c.id === connection.id)?.revision !== connection.revision
  form.value.connections = [...form.value.connections.filter(c => c.id !== connection.id), connection]
  if (!form.value.providerConnectionId) {
    form.value.providerConnectionId = connection.id
    form.value.modelName = connection.defaultModel
    connectionChanged({ connection, model: connection.models.find(m => m.id === connection.defaultModel) })
  } else if (form.value.providerConnectionId === connection.id) {
    form.value.providerConnectionVersion = connection.revision || ''
    if (connectionRevisionChanged) {
      form.value.webSearchEndpoint = ''
      form.value.webSearchShape = ''
      form.value.webSearchVerifiedAt = null
      form.value.webSearchImageCapable = null
      form.value.webSearchImageVerifiedAt = null
    }
    form.value.apiBaseUrl = connection.apiBaseUrl
    form.value.apiKey = connection.apiKey || ''
    connectionTestResult.value = ''
    const saved = JSON.parse(baseline.value || '{}')
    if (saved.providerConnectionId === connection.id) {
      saved.apiBaseUrl = connection.apiBaseUrl
      saved.providerConnectionVersion = connection.revision || ''
      if (connectionRevisionChanged) { saved.webSearchEndpoint = ''; saved.webSearchShape = '' }
      baseline.value = JSON.stringify(saved)
    }
  }
  try {
    const { data } = await api.get('/config/ai/connections')
    if (Array.isArray(data)) form.value.connections = data
  } catch { /* 已保存的连接仍保留在本地，重载可重试同步。 */ }
}
const connectionRemoved = id => {
  form.value.connections = form.value.connections.filter(c => c.id !== id)
  budgetSnapshots.delete(id)
  if (form.value.providerConnectionId === id) {
    form.value.providerConnectionId = ''; form.value.modelName = ''; form.value.apiBaseUrl = ''; form.value.apiKey = ''
    form.value.providerConnectionVersion = ''
    form.value.webSearchEndpoint = ''
    form.value.webSearchShape = ''
    form.value.webSearchVerifiedAt = null
    form.value.webSearchImageCapable = null
    form.value.webSearchImageVerifiedAt = null
    if (budgetConnectionId === id) budgetConnectionId = ''
  }
}
const testCurrentModel = async () => {
  if (!selectedConnection.value || !selectedModel.value || formBusy.value) return
  connectionTesting.value = true; connectionTestResult.value = ''
  try {
    const { data } = await api.post('/config/ai/connections/test', {
      ...selectedConnection.value, defaultModel: form.value.modelName
    }, { timeout: 35000 })
    connectionTestResult.value = `${data.message} · ${data.model} · ${data.elapsedMs} ms`
  } catch { /* API 层提示错误，不改动当前参数。 */ }
  finally { connectionTesting.value = false }
}
watch(() => `${form.value.providerConnectionId}:${form.value.modelName}`, () => { connectionTestResult.value = '' })

const refreshCharacters = async () => {
  const { data } = await api.get('/config/characters')
  form.value.availableCharacters = data
}

const openEdit = (row) => {
  editing.value = !!row
  charReadonly.value = !!row && !row.isCustom
  charForm.value = row
    ? { name: row.name, displayName: row.displayName, description: row.description, systemPrompt: row.systemPrompt }
    : { name: '', displayName: '', description: '', systemPrompt: '' }
  editDialog.value = true
}

const saveCharacter = async () => {
  if (!charForm.value.name.trim() || !charForm.value.displayName.trim()) {
    ElMessage.warning('标识与名称不能为空')
    return
  }
  charSaving.value = true
  try {
    if (editing.value) {
      await api.put(`/config/characters/${charForm.value.name}`, charForm.value)
    } else {
      await api.post('/config/characters', charForm.value)
    }
    ElMessage.success('人设已保存')
    editDialog.value = false
    await refreshCharacters()
  } finally { charSaving.value = false }
}

const removeCharacter = async (row) => {
  await api.delete(`/config/characters/${row.name}`)
  ElMessage.success('人设已删除')
  // 后端按 OrdinalIgnoreCase 清理引用，前端同样大小写不敏感，避免残留已删除人设
  if (form.value.personality && form.value.personality.toLowerCase() === String(row.name || '').toLowerCase()) {
    // 删除前若没有其他未保存修改，清除引用后直接对齐基线，避免出现永久假脏
    const wasClean = !isDirty.value
    form.value.personality = ''
    if (wasClean) baseline.value = JSON.stringify(configPayload())
  }
  await refreshCharacters()
}

const save = async (successMessage = 'AI 配置已保存') => {
  if (formBusy.value) return false
  if (formError.value) { ElMessage.warning(formError.value); return false }
  const payload = configPayload()
  saving.value = true
  try {
    await api.put('/config/ai', payload)
    // PUT 成功即服务端已接受本次提交：立刻以提交内容为新基线，
    // 之后回读失败也不能让表单永远显示「有修改未保存」。
    baseline.value = JSON.stringify(payload)
    // 手动保存的配置未必等于选中的预设，清掉选择/应用标记，避免「已选中=已应用」的误解。
    selectedPresetId.value = null
    appliedPresetId.value = null
    ElMessage.success(successMessage)
    // 回读是 best-effort 的服务端权威值同步，仍放在 saving=true 期间执行：
    // 表单保持禁用，回读覆盖不会吃掉用户在等待期间的新输入。
    // 回读失败只提示，脏状态以提交内容为准，loadError 保持 false。
    try {
      const converged = ingestConfig((await api.get('/config/ai')).data)
      if (converged == null) ElMessage.warning('配置已保存，但最新配置格式异常，请稍后刷新')
      else loadError.value = false
    } catch {
      ElMessage.warning('配置已保存，但读取最新配置失败，请稍后刷新')
    }
    return true
  } catch { return false /* API 层提示错误；保留未保存的草稿。 */ }
  finally { saving.value = false }
}

onMounted(async () => {
  await Promise.all([load(), loadPresets(), loadNetwork()])
})
</script>

<style scoped>
.ai-settings { min-width: 0; }
.ai-heading, .ai-title, .ai-actions, .ai-preset-toolbar, .ai-preset-note, .ai-save-bar, .ai-save-status { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; }
.ai-heading { justify-content: space-between; align-items: flex-start; gap: 16px; margin-bottom: 22px; }
.ai-title h2 { margin: 0; color: var(--panel-text); font-size: 20px; font-weight: 600; }
.ai-heading p { margin: 6px 0 0; color: var(--panel-text-muted); font-size: 13px; }
.ai-actions { gap: 8px; }
.ai-actions :deep(.el-button + .el-button), .ai-preset-item-actions :deep(.el-button + .el-button) { margin-left: 0; }
.ai-action-icon { margin-left: 6px; }
.ai-preset-toolbar { padding: 16px 18px; background: var(--panel-raised); border-radius: 10px; border: 1px solid var(--panel-border-soft); }
.ai-preset-toolbar label { font-size: 13px; color: var(--panel-text-regular); }
.ai-preset-toolbar :deep(.el-select) { width: 300px; max-width: 100%; }
.ai-preset-apply { display: inline-flex; }
.ai-preset-note { margin-top: 12px; font-size: 12px; color: var(--panel-text-regular); overflow-wrap: anywhere; }
.ai-preset-footnote { font-size: 12px; color: var(--panel-text-muted); line-height: 1.7; margin: 12px 0 0; }
.ai-preset-card { margin-bottom: 16px; }
.ai-option { display: flex; align-items: center; justify-content: space-between; gap: 16px; min-width: 0; }
.ai-option > span { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
.ai-option small { max-width: 50%; overflow: hidden; text-overflow: ellipsis; color: var(--panel-text-muted); font-size: 12px; font-weight: 400; }
.ai-warning { color: var(--el-color-warning); }
.ai-settings-form { display: flex; flex-direction: column; gap: 16px; }
.ai-primary-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 16px; }
.ai-section { min-width: 0; }
.ai-section-heading { display: flex; align-items: flex-start; gap: 10px; margin-bottom: 24px; }
.ai-section-heading > .el-icon { margin-top: 3px; color: var(--panel-accent-text); font-size: 18px; flex: none; }
.ai-section-heading > div { flex: 1; min-width: 0; }
.ai-section-heading h3 { margin: 0; color: var(--panel-text); font-size: 16px; font-weight: 600; }
.ai-section-heading p { margin: 5px 0 0; color: var(--panel-text-muted); font-size: 12px; line-height: 1.65; }
.ai-section-heading > .el-button { flex: none; padding-top: 2px; }
.ai-fields { display: grid; gap: 22px; }
.ai-connection-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.ai-connection-actions :deep(.el-button + .el-button) { margin-left: 0; }
.ai-connection-address { margin: 0; overflow-wrap: anywhere; }
.ai-context-grid, .ai-search-fields { grid-template-columns: repeat(2, minmax(0, 1fr)); column-gap: 32px; }
.ai-unit { color: var(--panel-text-muted); font-size: 12px; }
.ai-temperature { display: flex; align-items: center; gap: 20px; width: 100%; }
.ai-temperature :deep(.el-slider) { flex: 1; min-width: 0; margin: 0 8px; }
.ai-temperature :deep(.el-input-number) { width: 80px; flex: none; }
.ai-temperature :deep(.el-input-number .el-input__inner) { text-align: center; }
.ai-budget-collapse { border: 0; border-top: 1px solid var(--panel-border-soft); margin-top: 24px; }
.ai-budget-collapse :deep(.el-collapse-item__header) { height: auto; min-height: 56px; border: 0; gap: 10px; background: transparent; font-size: 14px; font-weight: 400; line-height: 1.6; }
.ai-budget-collapse :deep(.el-collapse-item__title) { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 4px 12px; flex: 1; min-width: 0; padding: 10px 0; }
.ai-budget-collapse :deep(.el-collapse-item__title small) { font-size: 12px; color: var(--panel-text-muted); }
.ai-budget-collapse :deep(.el-collapse-item__arrow) { margin-left: 0; }
.ai-budget-collapse :deep(.el-collapse-item__wrap) { border: 0; background: transparent; }
.ai-budget-collapse :deep(.el-collapse-item__content) { padding: 10px 0 0; }
.ai-budget-summary { padding: 16px; background: var(--panel-raised); border-radius: 8px; margin-top: 20px; }
.ai-budget-summary > div:first-child { display: flex; justify-content: space-between; flex-wrap: wrap; gap: 4px 12px; font-size: 12px; color: var(--panel-text-regular); margin-bottom: 10px; }
.ai-budget-summary p { margin: 8px 0 0; font-size: 12px; color: var(--panel-text-muted); line-height: 1.7; }
.ai-section-heading > .ai-search-master { display: flex; align-items: center; gap: 10px; color: var(--panel-text-regular); font-size: 13px; flex: none; }
.ai-search-content { display: flex; flex-direction: column; gap: 20px; }
.ai-search-route { max-width: 100%; }
.ai-search-route :deep(.el-radio-button__original-radio:disabled:checked + .el-radio-button__inner) { color: var(--panel-text-muted); }
.ai-search-fields { gap: 20px 32px; }
.ai-search-test { align-self: center; font-size: 12px; color: var(--panel-text-muted); padding: 0; }
.ai-search-test p { margin: 10px 0 4px; line-height: 1.6; }
.ai-search-test small { font-size: 12px; line-height: 1.7; }
.ai-search-content > .ai-budget-collapse { margin-top: 0; }
.ai-search-probe { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 10px 16px; padding: 12px 16px; border: 1px dashed var(--panel-border-soft); border-radius: 10px; }
.ai-network-outlet { display: flex; align-items: center; flex-wrap: wrap; gap: 10px 16px; padding: 12px 16px; border: 1px dashed var(--panel-border-soft); border-radius: 10px; }
.ai-network-outlet small { flex: 1; min-width: 240px; color: var(--panel-text-muted); font-size: 12px; line-height: 1.7; }
.ai-search-probe small { flex: 1; min-width: 240px; color: var(--panel-text-muted); font-size: 12px; line-height: 1.7; }
.ai-builtin-search { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 16px; padding: 16px 18px; border: 1px solid var(--panel-border-soft); border-radius: 10px; background: var(--panel-raised); }
.ai-builtin-search h4 { margin: 0; font-size: 14px; font-weight: 500; color: var(--panel-text); }
.ai-builtin-search p { margin: 6px 0 0; color: var(--panel-text-regular); font-size: 12px; line-height: 1.7; overflow-wrap: anywhere; }
.ai-builtin-search small { display: block; margin-top: 4px; font-size: 12px; color: var(--panel-text-muted); }
.ai-search-content > .ai-field { max-width: calc(50% - 16px); }
.ai-save-bar { justify-content: space-between; gap: 14px; padding: 4px 0; }
.ai-save-status { color: var(--panel-text-muted); font-size: 13px; }
.ai-save-status > span { width: 6px; height: 6px; border-radius: 50%; background: var(--el-color-success); }
.ai-save-status > span.is-dirty { background: var(--el-color-warning); }
.ai-form-error, .ai-load-error { margin-bottom: 0; }
.ai-load-error { margin-bottom: 16px; }
.ai-library-intro { color: var(--panel-text-muted); font-size: 13px; line-height: 1.7; margin: 0 0 16px; }
.ai-preset-list { max-height: 60vh; overflow: auto; overscroll-behavior: contain; }
.ai-preset-item { border: 1px solid var(--panel-border); border-radius: 10px; padding: 16px; }
.ai-preset-item + .ai-preset-item { margin-top: 12px; }
.ai-preset-item-title, .ai-preset-details, .ai-preset-item-footer, .ai-preset-item-actions { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.ai-preset-item-title strong { font-size: 14px; color: var(--panel-text); font-weight: 500; overflow-wrap: anywhere; }
.ai-preset-description { font-size: 13px; color: var(--panel-text-regular); line-height: 1.6; margin: 8px 0; overflow-wrap: anywhere; }
.ai-preset-details { gap: 6px 16px; margin-top: 8px; color: var(--panel-text-muted); font-size: 12px; overflow-wrap: anywhere; }
.ai-preset-address { margin: 6px 0 0; overflow-wrap: anywhere; }
.ai-preset-item-footer { justify-content: space-between; margin-top: 14px; gap: 12px; }
.ai-preset-item-footer > small { color: var(--panel-text-muted); font-size: 12px; }
.hint { width: 100%; color: var(--panel-text-muted); font-size: 12px; margin-top: 4px; line-height: 1.6; }
.probe-summary { margin-bottom: 12px; font-size: 13px; line-height: 1.7; }
.probe-desc { color: var(--panel-text-muted); font-size: 12px; }
.probe-footnote { color: var(--panel-text-muted); font-size: 12px; line-height: 1.7; margin-top: 12px; }
.probe-progress { display: flex; flex-direction: column; gap: 8px; }
.probe-progress-item { display: flex; align-items: center; gap: 10px; padding: 8px 12px; border: 1px solid var(--panel-border-soft); border-radius: 8px; }
.probe-progress-main { flex: 1; min-width: 0; }
.probe-progress-main code { font-size: 12px; }
.es-verdict { display: flex; align-items: flex-start; gap: 10px; font-size: 13px; line-height: 1.7; }
.es-hits { display: flex; flex-direction: column; gap: 8px; margin-top: 12px; }
.es-hit { display: block; padding: 8px 12px; border: 1px solid var(--panel-border-soft); border-radius: 8px; text-decoration: none; }
.es-hit:hover { border-color: var(--el-color-primary-light-5); background: var(--panel-raised); }
.es-hit-title { display: block; color: var(--panel-accent-text); font-size: 13px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.es-hit-url { display: block; color: var(--panel-text-muted); font-size: 12px; margin-top: 2px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
@media (max-width: 1100px) and (min-width: 901px), (max-width: 760px) { .ai-primary-grid { grid-template-columns: 1fr; } }
@media (max-width: 600px) {
  .ai-title h2 { font-size: 18px; }
  .ai-heading { margin-bottom: 18px; }
  .ai-heading > .ai-actions { width: 100%; }
  .ai-preset-toolbar { padding: 14px; }
  .ai-preset-toolbar label { width: 100%; }
  .ai-preset-toolbar :deep(.el-select) { width: 100%; }
  .ai-preset-toolbar > .el-button { margin-left: auto; }
  .ai-section-heading { margin-bottom: 20px; flex-wrap: wrap; }
  .ai-search-master { margin-left: 28px; width: calc(100% - 28px); justify-content: space-between; }
  .ai-context-grid, .ai-search-fields { grid-template-columns: 1fr; gap: 20px; }
  .ai-search-content > .ai-field { max-width: 100%; }
  .ai-search-route { display: flex; width: 100%; }
  .ai-search-route :deep(.el-radio-button) { flex: 1; min-width: 0; }
  .ai-search-route :deep(.el-radio-button__inner) { width: 100%; padding: 10px 6px; font-size: 13px; }
  .ai-budget-summary { padding: 12px; }
  .ai-save-bar > .ai-actions { width: 100%; justify-content: flex-end; }
  .ai-preset-item { padding: 12px; }
}
</style>
