import { registerRootComponent } from 'expo';
import { App } from './src/App';
import { definePushTask } from './src/push/task';

definePushTask();

registerRootComponent(App);
