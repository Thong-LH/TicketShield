import argparse
import sys
import time
from datetime import datetime, timezone
import requests

# Đảm bảo in tiếng Việt Unicode trơn tru trên Windows Command Prompt/PowerShell
if sys.stdout.encoding != "utf-8":
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except Exception:
        pass

DEFAULT_BASE_URL = "https://organizer-api.ticketshield.id.vn"
DEFAULT_EVENT_ID = "atsh-2026"
FALLBACK_TIER_ID = "c0000000-0000-0000-0000-000000000002"
CHROME_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) "
    "Chrome/130.0.0.0 Safari/537.36"
)
HEADLESS_UA = "HeadlessChrome/130.0.6723.70"


def print_separator(title: str) -> None:
    print("\n" + "=" * 64)
    print(f"  {title}")
    print("=" * 64)


def resolve_tier_id(base_url: str, event_id: str) -> str:
    try:
        resp = requests.get(f"{base_url}/api/organizer/events/{event_id}/tiers", timeout=10)
        if resp.status_code == 200:
            tiers = resp.json()
            if isinstance(tiers, list) and tiers:
                available = [t for t in tiers if (t.get("availableCount") or 0) > 0]
                picked = available[-1] if available else tiers[0]
                return picked.get("tierId") or picked.get("id") or FALLBACK_TIER_ID
    except Exception as ex:
        print(f"      [Cảnh báo] Không lấy được danh sách hạng vé ({ex}), dùng tier mặc định.")
    return FALLBACK_TIER_ID


def create_session(base_url: str, tier_id: str, ua: str) -> tuple[str, str, int]:
    resp = requests.get(
        f"{base_url}/api/organizer/orders/session",
        params={"tierId": tier_id},
        headers={"User-Agent": ua},
        timeout=10,
    )
    resp.raise_for_status()
    data = resp.json()
    issued_raw = data.get("issuedAtUtc")
    if isinstance(issued_raw, str) and issued_raw:
        issued_dt = datetime.fromisoformat(issued_raw.replace("Z", "+00:00"))
        server_now_ms = int(issued_dt.astimezone(timezone.utc).timestamp() * 1000)
    else:
        server_now_ms = int(time.time() * 1000)
    return data["sessionToken"], data["nonce"], server_now_ms


def print_response_summary(resp: requests.Response) -> None:
    try:
        body = resp.json()
    except Exception:
        body = {"raw": resp.text[:300]}

    if resp.status_code == 200:
        order_id = str(body.get("orderId", ""))[:8]
        print(f"      -> KẾT QUẢ: 200 OK [ALLOW] - Tạo giữ chỗ thành công (Order: {order_id}...)")
    elif resp.status_code == 403:
        code = body.get("code", "ChallengeRequired")
        decision = body.get("decision", "Challenge")
        risk = body.get("riskScore")
        risk_str = f" | Risk Score: {risk}" if risk is not None else ""
        print(f"      -> KẾT QUẢ: 403 [{decision.upper()}] ({code}){risk_str}")
    elif resp.status_code == 429:
        retry = body.get("retryAfterSeconds") or resp.headers.get("Retry-After")
        code = body.get("code", "PerimeterDefenseBlocked")
        print(f"      -> KẾT QUẢ: 429 TOO MANY REQUESTS [BLOCK] ({code}) - Retry-After: {retry}s")
    else:
        print(f"      -> KẾT QUẢ: HTTP {resp.status_code} - {body}")


def run_human_case(base_url: str, tier_id: str, run_id: int) -> None:
    print("[1/3] MÔ PHỎNG NGƯỜI THẬT (Human Fan):")
    print("      - Thao tác: Xem vé ~5s, nhịp bấm tự nhiên (std=290ms), trình duyệt sạch.")
    token, nonce, server_ms = create_session(base_url, tier_id, CHROME_UA)
    t_start = time.monotonic()
    time.sleep(5.0)
    client_ts = server_ms + int((time.monotonic() - t_start) * 1000)
    fp = f"fp_demo_human_{run_id}"
    resp = requests.post(
        f"{base_url}/api/organizer/orders/checkout",
        headers={"User-Agent": CHROME_UA},
        json={
            "tierId": tier_id,
            "quantity": 1,
            "buyerEmail": f"demo_human_{run_id}@gmail.com",
            "buyerName": "Nguyen Van Fan",
            "buyerPhone": "0912345678",
            "sessionToken": token,
            "deviceFingerprint": fp,
            "clientUserAgent": CHROME_UA,
            "telemetry": {
                "is_webdriver": 0,
                "virtual_gpu_detected": 0,
                "prototype_tampered": 0,
                "canvas_tampered": 0,
                "action_interval_std_dev": 290.0,
                "device_fingerprint": fp,
                "nonce": nonce,
                "client_timestamp": client_ts,
            },
        },
        timeout=15,
    )
    print_response_summary(resp)


def run_challenge_case(base_url: str, tier_id: str, run_id: int) -> None:
    print("\n[2/3] MÔ PHỎNG NGƯỜI BẤM CỰC NHANH (Fast Power-User / Vùng Xám):")
    print("      - Thao tác: Bấm gấp (std=55ms), checkout sau ~2.5s -> Rơi vào vùng nghi vấn.")
    token, nonce, server_ms = create_session(base_url, tier_id, CHROME_UA)
    t_start = time.monotonic()
    time.sleep(2.5)
    client_ts = server_ms + int((time.monotonic() - t_start) * 1000)
    fp = f"fp_demo_power_{run_id}"
    resp = requests.post(
        f"{base_url}/api/organizer/orders/checkout",
        headers={"User-Agent": CHROME_UA},
        json={
            "tierId": tier_id,
            "quantity": 1,
            "buyerEmail": f"demo_power_{run_id}@gmail.com",
            "buyerName": "Tran Sieu Nhanh",
            "buyerPhone": "0987654321",
            "sessionToken": token,
            "deviceFingerprint": fp,
            "clientUserAgent": CHROME_UA,
            "telemetry": {
                "is_webdriver": 0,
                "virtual_gpu_detected": 0,
                "prototype_tampered": 0,
                "canvas_tampered": 0,
                "action_interval_std_dev": 55.0,
                "device_fingerprint": fp,
                "nonce": nonce,
                "client_timestamp": client_ts,
            },
        },
        timeout=15,
    )
    print_response_summary(resp)


def run_bot_case(base_url: str, tier_id: str, run_id: int) -> None:
    print("[BOT ATTACK] MÔ PHỎNG BOT GOM VÉ TỰ ĐỘNG (Headless Scalper Bot):")
    print("      - Thao tác: Lấy sessionToken + nonce hợp lệ -> bắn checkout tức thì (0s).")
    print("      - Dấu vết gửi kèm: WebDriver=1, GPU ảo=1, giả mạo prototype=1, std=1.1ms.")
    token, nonce, server_ms = create_session(base_url, tier_id, HEADLESS_UA)
    fp = f"fp_demo_bot_{run_id}"
    t0 = time.perf_counter()
    resp = requests.post(
        f"{base_url}/api/organizer/orders/checkout",
        headers={"User-Agent": HEADLESS_UA},
        json={
            "tierId": tier_id,
            "quantity": 1,
            "buyerEmail": f"demo_bot_{run_id}@blackhat.io",
            "buyerName": "Puppeteer Bot V1",
            "buyerPhone": "0999999999",
            "sessionToken": token,
            "deviceFingerprint": fp,
            "clientUserAgent": HEADLESS_UA,
            "telemetry": {
                "is_webdriver": 1,
                "virtual_gpu_detected": 1,
                "prototype_tampered": 1,
                "canvas_tampered": 0,
                "action_interval_std_dev": 1.1,
                "device_fingerprint": fp,
                "nonce": nonce,
                "client_timestamp": server_ms,
            },
        },
        timeout=15,
    )
    elapsed_ms = round((time.perf_counter() - t0) * 1000, 1)
    print_response_summary(resp)
    print(f"      - Tổng thời gian phản hồi mạng: {elapsed_ms} ms")


def main() -> None:
    parser = argparse.ArgumentParser(description="TicketShield Anti-Bot Gateway Demo Attack Script")
    parser.add_argument("--url", default=DEFAULT_BASE_URL, help="Anti-Bot Gateway base URL")
    parser.add_argument("--event", default=DEFAULT_EVENT_ID, help="Event ID on Storefront")
    parser.add_argument(
        "--mode",
        choices=["bot", "challenge", "human", "all"],
        default="bot",
        help="Chọn kịch bản chạy (mặc định: bot)",
    )
    args = parser.parse_args()

    base_url = args.url.rstrip("/")
    tier_id = resolve_tier_id(base_url, args.event)
    run_id = int(time.time())

    print_separator("TICKETSHIELD AI - KỊCH BẢN DEMO TẤN CÔNG & PHÒNG THỦ GATEWAY-FIRST")
    print(f"Mục tiêu : {base_url}")
    print(f"Sự kiện  : {args.event} (Tier: {tier_id})")
    print(f"Run ID   : {run_id}\n")

    if args.mode in ("all", "human"):
        run_human_case(base_url, tier_id, run_id)
    if args.mode in ("all", "challenge"):
        run_challenge_case(base_url, tier_id, run_id)
    if args.mode in ("all", "bot"):
        run_bot_case(base_url, tier_id, run_id)

    print_separator("HOÀN TẤT - MỞ ORGANIZER AI DASHBOARD ĐỂ XEM SỐ LIỆU LIVE")
    print("Dashboard: https://ticketshield.id.vn/organizer (hoặc http://localhost:3000/organizer)\n")


if __name__ == "__main__":
    main()
