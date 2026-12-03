// Built-in plugin: Session Telemetry (live TPS, prompt cache hit rate, token breakdown & context window).
// Renders a compact item on the left side of the bottom status bar and opens a detailed metrics popover on click.

import { config, env, sessions, statusBar, ui } from 'octopus';

const ITEM_ID = 'octopus.session-telemetry.metrics';
const t = (zh, en) => ((env.language ?? '').startsWith('zh') ? zh : en);

let barItem;
let latest = null;
let invalidatePopover = () => {};

function fmtCount(n) {
  if (n == null || !Number.isFinite(n)) return '0';
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`;
  if (n >= 10_000) return `${(n / 1_000).toFixed(1)}k`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(2)}k`;
  return String(Math.round(n));
}

function fmtTps(tps, estimated) {
  if (!Number.isFinite(tps) || tps <= 0) return null;
  const num = tps >= 100 ? tps.toFixed(0) : tps.toFixed(1);
  return `${estimated ? '~' : ''}${num} tok/s`;
}

function fmtPercent(pct) {
  if (pct == null || !Number.isFinite(pct)) return null;
  return `${Math.round(pct)}%`;
}

function readOptions() {
  return {
    showTps: config.get('octopus.session-telemetry.showTps') ?? true,
    showCache: config.get('octopus.session-telemetry.showCacheHitRate') ?? true,
    showTokens: config.get('octopus.session-telemetry.showTokens') ?? false,
  };
}

function buildTooltip(s) {
  if (!s) {
    return t('当前没有活跃的智能体会话遥测数据。', 'No active agent session telemetry yet.');
  }
  const lines = [];
  const header = s.modelId ? `${s.agentName} · ${s.modelId}` : s.agentName;
  lines.push(header);

  const curTps = fmtTps(s.currentTps, s.isTpsEstimated);
  const avgTps = fmtTps(s.averageTps, false);
  if (curTps) {
    lines.push(
      t(
        `生成速度：${curTps}${avgTps && s.turnCount > 1 ? `（均值 ${avgTps}）` : ''}`,
        `Speed: ${curTps}${avgTps && s.turnCount > 1 ? ` (avg ${avgTps})` : ''}`
      )
    );
  }

  const cachePct = fmtPercent(s.cacheHitRate);
  const sessCachePct = fmtPercent(s.sessionCacheHitRate);
  if (cachePct) {
    lines.push(
      t(
        `缓存命中率：${cachePct}${sessCachePct && s.turnCount > 1 ? `（会话均值 ${sessCachePct}）` : ''}`,
        `Cache hit: ${cachePct}${sessCachePct && s.turnCount > 1 ? ` (session avg ${sessCachePct})` : ''}`
      )
    );
  }

  if (s.totalTokens > 0) {
    lines.push(
      t(
        `累计 Token：${fmtCount(s.totalTokens)}（输入 ${fmtCount(s.totalInputTokens)} / 缓存读 ${fmtCount(s.totalCachedReadTokens)} / 输出 ${fmtCount(s.totalOutputTokens)}）`,
        `Total tokens: ${fmtCount(s.totalTokens)} (in ${fmtCount(s.totalInputTokens)} / cache read ${fmtCount(s.totalCachedReadTokens)} / out ${fmtCount(s.totalOutputTokens)})`
      )
    );
  }

  if (s.contextSize > 0) {
    const ctxPct = Math.round((s.contextUsed / s.contextSize) * 100);
    lines.push(t(`上下文窗口：${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} (${ctxPct}%)`, `Context: ${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} (${ctxPct}%)`));
  }

  lines.push(t('点击查看完整会话性能明细', 'Click to view full session telemetry'));
  return lines.join('\n');
}

function refreshStatusBar() {
  if (!barItem) return;
  const s = latest;
  if (!s) {
    barItem.update({ visible: false, text: '' });
    return;
  }

  const opts = readOptions();
  const parts = [];

  if (opts.showTps) {
    const tpsText = fmtTps(s.currentTps, s.isTpsEstimated);
    if (tpsText) {
      parts.push(tpsText);
    } else if (s.isStreaming) {
      parts.push(t('生成中…', 'Streaming…'));
    }
  }

  if (opts.showCache) {
    const cacheText = fmtPercent(s.cacheHitRate);
    if (cacheText) {
      parts.push(t(`缓存 ${cacheText}`, `Cache ${cacheText}`));
    }
  }

  if (opts.showTokens && s.totalTokens > 0) {
    parts.push(`${fmtCount(s.totalTokens)} tok`);
  }

  if (parts.length === 0) {
    barItem.update({ visible: false, text: '' });
    return;
  }

  let level = 'default';
  if (s.isStreaming) {
    level = 'accent';
  } else if (s.cacheHitRate != null) {
    if (s.cacheHitRate >= 70) level = 'success';
    else if (s.cacheHitRate < 25 && s.lastInputTokens > 1000) level = 'warning';
  }

  barItem.update({
    visible: true,
    icon: s.isStreaming ? 'lucide:activity' : 'lucide:zap',
    text: parts.join(' · '),
    level,
    tooltip: buildTooltip(s),
  });
}

function metricRow(label, value, color) {
  return ui.row({ gap: 2, align: 'center' }, [
    ui.text(label, { variant: 'caption', color: 'muted', grow: 1 }),
    ui.text(value, { variant: 'caption', color: color ?? 'default' }),
  ]);
}

function renderTelemetryPopover() {
  const tick = ui.state(0);
  invalidatePopover = () => tick.set(tick.get() + 1);
  const s = latest;

  if (!s) {
    return ui.column({ gap: 2, width: 300 }, [
      ui.emptyState({
        icon: 'lucide:zap',
        title: t('暂无会话遥测数据', 'No session telemetry'),
        description: t('在智能体对话中发送一条消息后，这里会实时显示生成速度 (TPS) 与提示词缓存命中率。', 'Send a message in an agent session to see live TPS and prompt cache hit rate.'),
      }),
    ]);
  }

  const curTps = fmtTps(s.currentTps, s.isTpsEstimated) ?? '--';
  const avgTps = fmtTps(s.averageTps, false) ?? '--';
  const cachePct = fmtPercent(s.cacheHitRate) ?? '--';
  const sessCachePct = fmtPercent(s.sessionCacheHitRate) ?? '--';

  const rows = [
    ui.row({ gap: 2, align: 'center' }, [
      ui.text(t('会话性能遥测', 'Session Telemetry'), { variant: 'heading', grow: 1 }),
      ui.badge(
        s.isStreaming ? t('生成中', 'Streaming') : t(`${s.turnCount} 轮`, `${s.turnCount} turns`),
        { color: s.isStreaming ? 'accent' : 'default' }
      ),
    ]),
    ui.text(s.modelId ? `${s.agentName} · ${s.modelId}` : s.agentName, { variant: 'caption', color: 'muted' }),
    ui.divider(),
    metricRow(t('当前 / 上轮速度 (TPS)', 'Current / Last TPS'), curTps, s.isStreaming ? 'accent' : 'default'),
    metricRow(t('会话平均速度', 'Session Average TPS'), avgTps),
    metricRow(
      t('本轮缓存命中率', 'Last Turn Cache Hit'),
      cachePct,
      s.cacheHitRate != null && s.cacheHitRate >= 70 ? 'success' : 'default'
    ),
  ];

  if (s.cacheHitRate != null) {
    rows.push(
      ui.progress({
        value: Math.max(0, Math.min(1, s.cacheHitRate / 100)),
        color: s.cacheHitRate >= 70 ? 'success' : s.cacheHitRate < 25 ? 'warning' : 'accent',
      })
    );
  }

  if (s.turnCount > 1 && s.sessionCacheHitRate != null) {
    rows.push(metricRow(t('会话累计缓存命中率', 'Session Avg Cache Hit'), sessCachePct));
  }

  rows.push(ui.divider());
  rows.push(ui.text(t('Token 明细（累计 / 上轮）', 'Tokens (Total / Last Turn)'), { variant: 'caption', color: 'muted' }));
  rows.push(metricRow(t('输入 Input', 'Input'), `${fmtCount(s.totalInputTokens)} / ${fmtCount(s.lastInputTokens)}`));
  rows.push(metricRow(t('缓存读取 Cache Read', 'Cache Read'), `${fmtCount(s.totalCachedReadTokens)} / ${fmtCount(s.lastCachedReadTokens)}`, s.totalCachedReadTokens > 0 ? 'success' : 'muted'));
  if (s.totalCachedWriteTokens > 0 || s.lastCachedWriteTokens > 0) {
    rows.push(metricRow(t('缓存写入 Cache Write', 'Cache Write'), `${fmtCount(s.totalCachedWriteTokens)} / ${fmtCount(s.lastCachedWriteTokens)}`));
  }
  rows.push(metricRow(t('输出 Output', 'Output'), `${fmtCount(s.totalOutputTokens)} / ${fmtCount(s.lastOutputTokens)}`));
  if (s.totalThoughtTokens > 0 || s.lastThoughtTokens > 0) {
    rows.push(metricRow(t('思考 Thought', 'Thought'), `${fmtCount(s.totalThoughtTokens)} / ${fmtCount(s.lastThoughtTokens)}`));
  }
  if (s.lastTurnDurationSeconds > 0) {
    rows.push(metricRow(t('上轮耗时', 'Last Turn Duration'), `${s.lastTurnDurationSeconds.toFixed(2)}s`));
  }

  if (s.contextSize > 0) {
    const ratio = Math.max(0, Math.min(1, s.contextUsed / s.contextSize));
    rows.push(ui.divider());
    rows.push(metricRow(t('上下文窗口', 'Context Window'), `${fmtCount(s.contextUsed)} / ${fmtCount(s.contextSize)} (${Math.round(ratio * 100)}%)`));
    rows.push(ui.progress({ value: ratio, color: ratio > 0.85 ? 'warning' : 'accent' }));
  }

  if (s.costAmount != null && s.costAmount > 0) {
    const currency = s.costCurrency ?? 'USD';
    rows.push(metricRow(t('会话费用', 'Session Cost'), `${currency === 'USD' ? '$' : `${currency} `}${s.costAmount.toFixed(4)}`));
  }

  return ui.column({ gap: 1.5, width: 320 }, rows);
}

export function activate(ctx) {
  latest = sessions.activeTelemetry ?? null;

  barItem = statusBar.create(ITEM_ID);
  barItem.popover = {
    render: () => renderTelemetryPopover(),
  };
  ctx.subscriptions.push(barItem);

  ctx.subscriptions.push(
    sessions.onDidChangeTelemetry(snapshot => {
      latest = snapshot ?? null;
      refreshStatusBar();
      invalidatePopover();
    })
  );

  ctx.subscriptions.push(
    config.onDidChange(() => {
      refreshStatusBar();
      invalidatePopover();
    })
  );

  ctx.subscriptions.push(
    env.onDidChangeLanguage(() => {
      refreshStatusBar();
      invalidatePopover();
    })
  );

  refreshStatusBar();
}
