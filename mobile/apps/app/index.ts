import { registerRootComponent } from 'expo';
import { App } from './src/App';
import { definePushTask } from './src/push/task';
import { defineSpikeTask } from './src/spike-task';

defineSpikeTask();
definePushTask();

registerRootComponent(App);
