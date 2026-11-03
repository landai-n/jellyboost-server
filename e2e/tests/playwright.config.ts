import { defineConfig, devices } from '@playwright/test';

const scale = Number(process.env.JB_TIMEOUT_SCALE || 1) || 1;
const port = process.env.JB_PORT || '8096';
export default defineConfig({
  testDir: './specs',
  timeout: 90_000 * scale,
  expect: { timeout: 5_000 * scale },
  retries: process.env.CI ? 1 : 0,
  workers: 1,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: process.env.JB_URL || `http://localhost:${port}`,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [
    {
      name: 'smoke',
      testMatch: /smoke\.spec\.ts/,
      use: {
        ...devices['Desktop Chrome'],
        launchOptions: { args: ['--autoplay-policy=no-user-gesture-required'] },
      },
    },
    {
      // Jellyboost Discover (fork only: every test skips unless JB_FORK=1); needs the stub from docker-compose.yml
      name: 'discover',
      testMatch: /discover\.spec\.ts/,
      use: {
        ...devices['Desktop Chrome'],
      },
    },
    {
      // Jellyboost built-in archive (fork only: every test skips unless JB_FORK=1); needs the LTS volume, the lts-watch
      // sidecar and the archive media from docker-compose.yml / media/generate.sh. Runs last: it adds its own libraries.
      name: 'archive',
      testMatch: /archive\.spec\.ts/,
      use: {
        ...devices['Desktop Chrome'],
      },
    },
  ],
});
