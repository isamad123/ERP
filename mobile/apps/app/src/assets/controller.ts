// The controller of the person's own assets (slice S1.71c, finding 9; FR-HRM-AST-06): the list, confirming receipt and asking to give an asset back, all with the server.
import { acknowledgeAsset, fetchMyAssets, requestAssetReturn } from '@erp/mobile-api-client';
import type { MyAsset } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export class AssetsController extends Guarded {
  mine(): Promise<Loaded<MyAsset[]>> {
    return this.read(fetchMyAssets);
  }

  acknowledge(id: string): Promise<Acted<void>> {
    return this.act((api) => acknowledgeAsset(api, id));
  }

  askReturn(id: string, note: string): Promise<Acted<void>> {
    return this.act((api) => requestAssetReturn(api, id, note));
  }
}
