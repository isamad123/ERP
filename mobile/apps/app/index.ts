import { registerRootComponent } from 'expo';
import { App } from './src/App';
import { defineSpikeTask } from './src/spike-task';

defineSpikeTask();

registerRootComponent(App);
