/* shop50 frontend — vanilla JS, no frameworks. */
"use strict";

// Catalog API is same-origin (this page is served by Catalog Service).
// Order API base can be overridden via window.ORDER_API_BASE.
var CATALOG_API = window.CATALOG_API_BASE || "/api";
var ORDER_API = window.ORDER_API_BASE || "http://127.0.0.1:8082/api";

// Synthetic, documented test credentials (see BASE_LOGIC.md). Not secrets.
var USERS = {
  alice: "alice-dev-token-2024",
  bob: "bob-dev-token-2024",
  carol: "carol-dev-token-2024"
};

var state = { user: "alice", products: [], selectedId: null };

function authHeaders() {
  return { "Authorization": "Bearer " + USERS[state.user] };
}

function $(id) { return document.getElementById(id); }

function fetchJson(url, options) {
  return fetch(url, options).then(function (resp) {
    return resp.json().catch(function () { return null; }).then(function (body) {
      return { status: resp.status, ok: resp.ok, body: body };
    });
  });
}

function loadProducts() {
  return fetchJson(CATALOG_API + "/products").then(function (res) {
    if (!res.ok) { alert("Failed to load products: HTTP " + res.status); return; }
    state.products = res.body || [];
    renderProducts();
  });
}

function renderProducts() {
  var tbody = $("products-body");
  tbody.innerHTML = "";
  state.products.forEach(function (p) {
    var tr = document.createElement("tr");
    [p.id, p.sku, p.name, p.price.toFixed(2), p.stockQuantity].forEach(function (v) {
      var td = document.createElement("td");
      td.textContent = v;
      tr.appendChild(td);
    });
    var tdBtn = document.createElement("td");
    var btn = document.createElement("button");
    btn.textContent = "Details";
    btn.addEventListener("click", function () { showDetail(p.id); });
    tdBtn.appendChild(btn);
    tr.appendChild(tdBtn);
    tbody.appendChild(tr);
  });
}

function showDetail(id) {
  fetchJson(CATALOG_API + "/products/" + id).then(function (res) {
    if (!res.ok) { alert("Product not found"); return; }
    var p = res.body;
    state.selectedId = id;
    $("detail-section").classList.remove("hidden");
    $("detail-info").innerHTML =
      "<b>" + p.name + "</b> (SKU " + p.sku + ", id " + p.id + ")<br/>" +
      "Price: " + p.price.toFixed(2) + "<br/>Stock: " + p.stockQuantity + "<br/>" +
      (p.description || "");
    $("order-result").textContent = "";
  });
}

function createOrder() {
  if (state.selectedId === null) return;
  var qty = parseInt($("qty-input").value, 10);
  var el = $("order-result");
  el.textContent = "";
  fetchJson(ORDER_API + "/orders", {
    method: "POST",
    headers: Object.assign({ "Content-Type": "application/json" }, authHeaders()),
    body: JSON.stringify({ items: [{ productId: state.selectedId, quantity: qty }] })
  }).then(function (res) {
    if (res.status === 201) {
      el.textContent = "Order #" + res.body.id + " created, total " + res.body.total.toFixed(2);
      loadProducts();
      loadOrders();
    } else {
      var msg = res.body && res.body.error ? res.body.error : "HTTP " + res.status;
      el.textContent = "Error: " + msg + (res.body && res.body.details ? " " + JSON.stringify(res.body.details) : "");
    }
  }).catch(function (err) {
    el.textContent = "Network error: " + err;
  });
}

function loadOrders() {
  fetchJson(ORDER_API + "/orders", { headers: authHeaders() }).then(function (res) {
    var box = $("orders-list");
    box.innerHTML = "";
    if (res.status === 401) { box.textContent = "Unauthorized (check selected user token)"; return; }
    if (!res.ok) { box.textContent = "Failed to load orders: HTTP " + res.status; return; }
    (res.body || []).forEach(function (o) {
      var div = document.createElement("div");
      div.className = "order";
      var lines = o.items.map(function (it) {
        return it.sku + " x" + it.quantity + " @ " + it.unitPrice.toFixed(2);
      }).join("; ");
      div.textContent = "#" + o.id + " [" + o.status + "] total " + o.total.toFixed(2) + " — " + lines;
      box.appendChild(div);
    });
    if (!(res.body || []).length) box.textContent = "No orders yet.";
  });
}

function loadMe() {
  fetchJson(ORDER_API + "/me", { headers: authHeaders() }).then(function (res) {
    $("me-info").textContent = res.ok
      ? "authenticated as " + res.body.username + " (id " + res.body.userId + ")"
      : "not authenticated";
  });
}

document.addEventListener("DOMContentLoaded", function () {
  $("user-select").addEventListener("change", function (e) {
    state.user = e.target.value;
    loadMe();
    loadOrders();
  });
  $("order-btn").addEventListener("click", createOrder);
  $("refresh-orders").addEventListener("click", loadOrders);
  loadMe();
  loadProducts();
  loadOrders();
});
