// Optional DOM smoke test with real local HTTP APIs (not a real browser).
const assert = require("node:assert/strict");
const { JSDOM, VirtualConsole } = require("jsdom");
(async () => {
    let stubDetail = false;
    const errors = [];
    const vc = new VirtualConsole();
    vc.on("jsdomError", e => errors.push(e.message));
    const dom = await JSDOM.fromURL("http://127.0.0.1:8081/", {
        resources: "usable", runScripts: "dangerously", virtualConsole: vc,
        beforeParse(w) {
            w.fetch = (url, options) => {
                const resolved = new URL(url, w.location.href);
                if (stubDetail && resolved.pathname === "/api/products/1") {
                    return Promise.resolve(new Response(JSON.stringify({
                        id:1, sku:"SYN-TEST", name:"<em>literal</em>",
                        price:1, stockQuantity:1, description:"<b>description</b>"
                    }), {status:200, headers:{"Content-Type":"application/json"}}));
                }
                return fetch(resolved, options);
            };
        }
    });
    const document = dom.window.document;
    const $ = id => document.getElementById(id);
    const wait = async (test, message) => {
        for (let i=0; i<100; i++) {
            if (test()) return;
            await new Promise(resolve => setTimeout(resolve, 50));
        }
        throw Error(message);
    };
    try {
        await wait(() => document.querySelectorAll("#products-body tr").length === 8 && $("me-info").textContent.includes("alice"), "initial load");
        document.querySelector("#products-body button").click();
        await wait(() => $("detail-info").textContent.includes("SKU"), "details");
        $("qty-input").value = "1";
        $("order-btn").click();
        await wait(() => /Order #\d+ created/.test($("order-result").textContent), "create order");
        const id = $("order-result").textContent.match(/Order #(\d+)/)[1];
        await wait(() => $("orders-list").textContent.includes("#"+id+" "), "own order");
        $("user-select").value = "bob";
        $("user-select").dispatchEvent(new dom.window.Event("change"));
        await wait(() => $("me-info").textContent.includes("bob") && $("orders-list").textContent.includes("#3 ") && !$("orders-list").textContent.includes("#"+id+" "), "user switch");
        stubDetail = true;
        document.querySelector("#products-body button").click();
        await wait(() => $("detail-info").textContent.includes("<em>literal</em>"), "literal text");
        assert.equal($("detail-info").querySelectorAll("em").length, 0);
        assert.equal($("detail-info").querySelectorAll("b").length, 1);
        assert.deepEqual(errors, []);
        console.log("DOM smoke PASS: catalog/details/order/user switch/literal text; real HTTP APIs, simulated DOM, not browser");
    } finally { dom.window.close(); }
})().catch(e => {console.error(e); process.exitCode=1;});
