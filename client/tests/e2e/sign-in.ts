import { expect, type Page } from '@playwright/test';
import { setTimeout } from 'node:timers/promises';

export async function signIn(page: Page, account: 'admin' | 'teacher' | 'student') {
    await page.goto('/auth');
    await page.getByLabel('Email', { exact: true }).fill(`${account}@lernumi.test`);
    await page.getByLabel('Password', { exact: true }).fill(process.env.E2E_PASSWORD ?? 'LernumiDemo123!');

    async function submit() {
        const login = page.waitForResponse(response => response.request().method() === 'POST' && response.url().endsWith('/api/v1/auth/login'));
        await page.getByRole('button', { name: 'Sign in', exact: true }).click();
        return login;
    }

    let result = await submit();
    if (result.status() === 429) {
        const seconds = Number(result.headers()['retry-after']);
        if (Number.isInteger(seconds) && seconds >= 1 && seconds <= 60) {
            await setTimeout(seconds * 1000 + 250);
            result = await submit();
        }
    }

    expect(result.status()).toBe(200);
    await expect(page).toHaveURL(/\/navigation\/dashboard/, { timeout: 60_000 });
}
