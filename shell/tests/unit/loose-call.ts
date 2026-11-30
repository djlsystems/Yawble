import type { YawbleApi } from '../../src/shared/api';

/** A core call as a fake core writes it: any method name, any params. */
export type LooseCall = (method: string, params?: any) => Promise<any>;

/** An api's call for a fake that passes on a method it is given by name. */
export const asLoose = (call: YawbleApi['call']): LooseCall => call as unknown as LooseCall;
