const byId = id => document.getElementById(id);
const stock = byId("stock"), quantity = byId("qty"), reserve = byId("reserve");
const message = byId("message"), retry = byId("retry");
const productId = "sample-001";
let available = 0, working = false;
let attempt = JSON.parse(sessionStorage.getItem("orchard-attempt") || "null");
function controls() {
  reserve.disabled = quantity.disabled = working || !!attempt || available < 1;
  retry.hidden = true;
}
async function json(url, options) {
  const response = await fetch(url, {cache:"no-store", signal:AbortSignal.timeout(10000), ...options});
  if (!response.ok) throw new Error("Request failed");
  return response.json();
}
async function refresh() {
  stock.textContent = "Checking availability…";
  available = 0;
  const product = await json("/products/" + productId);
  available = product.available;
  quantity.max = available;
  quantity.value = Math.max(1, Math.min(Number(quantity.value), available));
  stock.textContent = available ? available + " available" : "Sold out";
}
async function update() {
  if (working) return;
  working = true;
  controls();
  let showRetry = false;
  try {
    if (attempt) {
      message.textContent = "Reserving your journal…";
      if (!attempt.accepted) {
        const {attemptId, productId, quantity} = attempt;
        await json("/attempts", {method:"POST",headers:{"Content-Type":"application/json"},
          body:JSON.stringify({attemptId, productId, quantity})});
        attempt.accepted = true;
        sessionStorage.setItem("orchard-attempt", JSON.stringify(attempt));
      }
      let result;
      for (let poll = 0; poll < 8; poll++) {
        result = await json("/attempts/" + attempt.attemptId);
        if (result.status !== "pending") break;
        if (poll < 7) await new Promise(resolve => setTimeout(resolve, 450));
      }
      if (result.status === "pending") {
        message.textContent = "Your reservation is still pending. Check again for an update.";
        stock.textContent = "Awaiting reservation result";
        showRetry = true;
        return;
      }
      message.textContent = result.status === "reserved"
        ? "Reserved " + result.quantity + ". Your reference is " + result.reservationId + "."
        : "Another shopper reserved the remaining stock. Availability has been updated.";
      attempt = null;
      sessionStorage.removeItem("orchard-attempt");
    }
    await refresh();
  } catch {
    showRetry = true;
    if (!attempt) stock.textContent = "Availability unavailable. Try again.";
    else message.textContent = "Connection interrupted. Try again to check the same reservation.";
  } finally {
    working = false;
    controls();
    retry.textContent = attempt?.accepted ? "Check again" : "Try again";
    retry.hidden = !showRetry;
  }
}
document.querySelector("form").addEventListener("submit", event => {
  event.preventDefault();
  if (working || attempt || reserve.disabled) return;
  attempt = {attemptId:crypto.randomUUID(), productId, quantity:Number(quantity.value)};
  sessionStorage.setItem("orchard-attempt",JSON.stringify(attempt));
  update();
});
retry.addEventListener("click",update);
update();
