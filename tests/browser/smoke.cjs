/* Optional browser smoke test. Run only against isolated synthetic shop50 dev profile.
   playwright and a Chromium browser must be installed outside application containers. */
const assert = require("node:assert/strict");
const { chromium } = require("playwright");

(async () => {
    const browser = await chromium.launch({
        headless: true,
        ...(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {})
    });
    try {
        const page = await browser.newPage();
        const errors = [];
        page.on("pageerror", e => errors.push(e.message));
        await page.goto("http://127.0.0.1:8081/");
        await page.waitForFunction(() => document.querySelectorAll("#products-body tr").length === 8);
        await page.waitForFunction(() => document.querySelector("#me-info").textContent.includes("alice"));
        await page.locator("#products-body tr").first().getByRole("button", { name: "Details" }).click();
        await page.waitForFunction(() => document.querySelector("#detail-info").textContent.includes("SKU"));
        await page.locator("#qty-input").fill("1");
        await page.locator("#order-btn").click();
        await page.waitForFunction(() => /Order #\d+ created/.test(document.querySelector("#order-result").textContent));
        const created = (await page.locator("#order-result").textContent()).match(/Order #(\d+)/)[1];
        await page.waitForFunction(id => document.querySelector("#orders-list").textContent.includes("#" + id + " "), created);
        await page.selectOption("#user-select", "bob");
        await page.waitForFunction(() => document.querySelector("#me-info").textContent.includes("bob"));
        await page.waitForFunction(id => document.querySelector("#orders-list").textContent.includes("#3 ") && !document.querySelector("#orders-list").textContent.includes("#" + id + " "), created);
        await page.route("**/api/products/1", route => route.fulfill({
            status: 200, contentType: "application/json",
            body: JSON.stringify({id:1,sku:"SYN-TEST",name:"<em>literal</em>",price:1,stockQuantity:1,description:"<b>description</b>"})
        }));
        await page.locator("#products-body tr").first().getByRole("button", { name: "Details" }).click();
        await page.waitForFunction(() => document.querySelector("#detail-info").textContent.includes("<em>literal</em>"));
        assert.equal(await page.locator("#detail-info em").count(), 0);
        assert.equal(await page.locator("#detail-info b").count(), 1);
        assert.deepEqual(errors, []);
        console.log("Browser smoke: PASS (catalog/detail/create/user switch/own orders/literal text)");
    } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });
