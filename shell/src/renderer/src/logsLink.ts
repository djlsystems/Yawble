import { shallowRef } from 'vue';

let seq = 0;
/** A link to the Logs page's Retention panel: a new number each time one is followed; null once the person goes elsewhere. */
export const logsRetentionRequest = shallowRef<number | null>(null);
/** Opens the Logs page with its Retention panel open (Health's Logs warning). */
export function openLogsRetention(): void { logsRetentionRequest.value = ++seq; }
