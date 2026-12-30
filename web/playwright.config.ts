import {defineConfig} from '@playwright/test';

export default defineConfig({
  testDir:'tests',
  outputDir:'../artifacts/acceptance/web-tests',
  use:{baseURL:'http://127.0.0.1:4317',channel:'chrome',headless:true,viewport:{width:1260,height:840}},
  webServer:{command:'npm exec -- vite preview --host 127.0.0.1 --port 4317 --strictPort',url:'http://127.0.0.1:4317',reuseExistingServer:false},
  workers:1,
  reporter:'list'
});
