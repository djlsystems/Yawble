// First: the theme (data-theme on <html>) is set before any style is applied or anything is mounted, so the window
// never shows the other theme first.
import './theme';
import { createApp } from 'vue';
import './styles.css';
import './terminal-theme.css';
import App from './App.vue';

// One page, two kinds of window: the main window, and an agent's terminal window (#terminal/<memberId>). The terminal
// window's code is fetched only by a terminal window: a static import here would put it in the first screen's script
// of every main window and remote view (the build gives what an entry imports to the first screen's file).
const terminal = /^#terminal\/(\d+)$/.exec(window.location.hash);
if (terminal) void import('./TerminalApp.vue').then(({ default: TerminalApp }) => createApp(TerminalApp, { memberId: Number(terminal[1]) }).mount('#app'));
else createApp(App).mount('#app');
