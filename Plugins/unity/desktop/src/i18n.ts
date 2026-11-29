import type { DesktopPluginHost } from '@dotcraft/plugin'
import { useSyncExternalStore } from 'react'

type Locale = 'en' | 'zh-Hans'

export interface UnityStrings {
  readonly openInUnity: string
  readonly hubRequired: string
  readonly hostTooOld: string
  readonly alreadyOpen: string
  readonly openFailed: string
  readonly openFailedDetail: string
  readonly taskWakeStarted: string
  readonly taskWakeGeneric: string
  readonly taskWakeFinished: string
  readonly taskWakeFailed: string
  readonly taskWakeStopped: string
  readonly taskWakeLost: string
  readonly taskStopStopped: string
  readonly taskStopStopping: string
}

const CATALOG: Record<Locale, UnityStrings> = {
  en: {
    openInUnity: 'Open in Unity',
    hubRequired: 'Unity Hub 3.22 or later is required',
    hostTooOld: 'Update DotCraft to use this',
    alreadyOpen: 'This project is already open in Unity',
    openFailed: 'Unable to open Unity',
    openFailedDetail: 'Unable to open Unity: {detail}',
    taskWakeStarted: 'Started by Unity execution: {label}',
    taskWakeGeneric: 'Started by a Unity execution',
    taskWakeFinished: 'Unity execution finished: {label}',
    taskWakeFailed: 'Unity execution failed: {label}',
    taskWakeStopped: 'Unity execution stopped: {label}',
    taskWakeLost: 'Unity execution lost: {label}',
    taskStopStopped: 'Stopped Unity execution',
    taskStopStopping: 'Stopping Unity execution'
  },
  'zh-Hans': {
    openInUnity: '在 Unity 中打开',
    hubRequired: '需要 Unity Hub 3.22 或更高版本',
    hostTooOld: '请先更新 DotCraft',
    alreadyOpen: '这个项目已在 Unity 中打开',
    openFailed: '无法打开 Unity',
    openFailedDetail: '无法打开 Unity：{detail}',
    taskWakeStarted: '由 Unity 执行触发：{label}',
    taskWakeGeneric: '由 Unity 执行触发',
    taskWakeFinished: 'Unity 执行已完成：{label}',
    taskWakeFailed: 'Unity 执行失败：{label}',
    taskWakeStopped: 'Unity 执行已停止：{label}',
    taskWakeLost: 'Unity 执行已中断：{label}',
    taskStopStopped: '已停止 Unity 执行',
    taskStopStopping: '正在停止 Unity 执行'
  }
}

export function getStrings(locale: string): UnityStrings {
  return locale === 'zh-Hans' ? CATALOG['zh-Hans'] : CATALOG.en
}

export function useStrings(host: DesktopPluginHost): UnityStrings {
  const locale = useSyncExternalStore(
    (listener) => host.environment.onChange(listener),
    () => host.environment.locale
  )
  return getStrings(locale)
}

export function fill(template: string, values: Record<string, string | number>): string {
  return template.replace(/\{(\w+)\}/g, (match, key: string) => (key in values ? String(values[key]) : match))
}
