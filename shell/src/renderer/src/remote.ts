import { createApp, watch } from 'vue';
import { createRemoteApi } from './remoteApi';
import { loadRemoteAccess } from './remoteAccess';
import { viewSocketUrls } from './remoteViewToken';
import { createDeviceSigning } from './deviceEnrol';
import { chooseSigner } from './parentSigner';

// The remote view's entry: the window API over a WebSocket instead of Electron's preload bridge, then the very same
// screens as the desktop window (main.ts picks the main window or an agent's terminal window by the hash). main.ts
// loads the theme first; with window.yawble.remote set, it keeps this viewer's own choice (theme.ts REMOTE_THEME_KEY).
// The viewer's access (full, or read for a Visitor) comes from core.getInfo on each connect (the socket opens after
// this listener is added): the screens mount at once and the chip and disabled buttons follow (remoteAccess.ts).
// Embedded in the cloud page with a view token (?view=...), the socket opens with that token and each later connection
// with a new one asked of the cloud page (remoteViewToken.ts).
// Signed calls (deviceEnrol.ts): in the cloud site's frame (?embed=1 in a parent) the site's page signs for the view
// over postMessage; elsewhere the local key signs for the computer in the page's address (/i/<id>/ui/), unsigned with
// no IndexedDB (parentSigner.ts). On each connect the view asks device.status, signs every call once its key is
// enrolled, and shows the Enrol banner when it is not.
const device = createDeviceSigning({ loadSigner: chooseSigner(window) });
const urls = viewSocketUrls();
const api = urls ? createRemoteApi(urls.first, urls.next, device.signer) : createRemoteApi(undefined, undefined, device.signer);
device.attach(api.call);
window.yawble = api;
api.onEvent((e) => {
  if (e.event !== 'remote.connected') return;
  void loadRemoteAccess(api.getInfo);
  void device.check();
});
// The Enrol banner's code is fetched the first time the banner has something to show: a browser that is enrolled (or a
// computer that does not ask) never fetches it, and it is not part of the first screen.
void import('./main').then(() => {
  let fetched = false;
  watch(() => device.view.show, (show) => {
    if (!show || fetched) return;
    fetched = true;
    void import('./components/DeviceEnrolBanner.vue').then(({ default: DeviceEnrolBanner }) => {
      const host = document.createElement('div');
      host.id = 'device-enrol-host';
      document.body.appendChild(host);
      createApp(DeviceEnrolBanner, { device }).mount(host);
    });
  }, { immediate: true });
});
