import type { DesktopPluginBackgroundTaskPresenter } from '@dotcraft/plugin'
import { fill, getStrings } from './i18n'
import { UnityIcon } from './UnityIcon'

export const UNITY_BACKGROUND_TASK_PRESENTER: DesktopPluginBackgroundTaskPresenter = {
  icon: UnityIcon,
  formatWakeLabel({ label, status, locale }) {
    const strings = getStrings(locale)
    if (!label) return strings.taskWakeGeneric
    const template = status === 'completed'
      ? strings.taskWakeFinished
      : status === 'failed'
        ? strings.taskWakeFailed
        : status === 'cancelled' || status === 'stopped'
          ? strings.taskWakeStopped
          : status === 'lost'
            ? strings.taskWakeLost
            : strings.taskWakeStarted
    return fill(template, { label })
  },
  formatStopLabel({ stopping, locale }) {
    const strings = getStrings(locale)
    return stopping ? strings.taskStopStopping : strings.taskStopStopped
  }
}
