import type { DesktopPluginActivate } from '@dotcraft/plugin'
import { UNITY_BACKGROUND_TASK_PRESENTER } from './UnityBackgroundTasks'
import { UnityHeaderAction } from './UnityHeaderAction'

export const activate: DesktopPluginActivate = (host) => {
  host.ui.add('thread.header.actions', UnityHeaderAction)
  host.backgroundTasks.register('unity', UNITY_BACKGROUND_TASK_PRESENTER)
}
