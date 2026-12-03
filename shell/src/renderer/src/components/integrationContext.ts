import { inject, type ComputedRef, type InjectionKey, type Ref } from 'vue';
import type { ApiRow, McpServerInfo } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import type DiscoverChecklist from './DiscoverChecklist.vue';

/**
 * What IntegrationDialog shares with its per-kind sections (IntegrationApiSection, IntegrationMcpSection,
 * IntegrationCliLogin): the busy state and error line of the one dialog, its first load, and the rows the header and
 * the Offer to row read.
 */
export interface IntegrationContext {
  api: YawbleApi;
  error: Ref<string | null>;
  busy: Ref<boolean>;
  /** What is running while busy (save, discover, oauth, signin, signin-save, replace:<var>, offer, login): that button shows the spinner. */
  doing: Ref<string | null>;
  /** The first load (the row, its sign-in state) has answered. */
  loaded: Ref<boolean>;
  note: Ref<string | null>;
  /** Connections, sign-ins, API setup and secrets need "Credentials, connections and sign-ins" in a remote view. */
  remote: ComputedRef<boolean>;
  checklist: Ref<InstanceType<typeof DiscoverChecklist> | null>;
  mcpInfo: Ref<McpServerInfo | null>;
  apiInfo: Ref<ApiRow | null>;
  /** The API's name once it exists (the dialog's name, or what the first save gave it). */
  apiName: Ref<string>;
  /** True once Save has finished: the API is kept (Cancel does not remove it). */
  kept: Ref<boolean>;
  /** Reads the row again. */
  load(): Promise<void>;
  /** Tells the dialog's owner something was saved. */
  saved(): void;
  /** Closes the dialog without asking. */
  done(): void;
}

export const INTEGRATION_CONTEXT: InjectionKey<IntegrationContext> = Symbol('integration');

export function useIntegrationContext(): IntegrationContext {
  const ctx = inject(INTEGRATION_CONTEXT);
  if (!ctx) throw new Error('an integration section is used outside IntegrationDialog');
  return ctx;
}
