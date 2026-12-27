"""W5 administrator runtime API checks."""

from fastapi.testclient import TestClient

from src.api.main import app


client = TestClient(app)


def test_admin_modes_expose_exactly_three_platform_modes() -> None:
    response = client.get("/api/admin/modes")

    assert response.status_code == 200
    assert {mode["id"] for mode in response.json()["modes"]} == {
        "solo",
        "offline_online",
        "production",
    }


def test_admin_runtime_status_includes_durable_state_and_transactions() -> None:
    response = client.get("/api/admin/runtime/status")

    assert response.status_code == 200
    assert response.json()["state"]["desired_mode"] in {
        "solo",
        "offline_online",
        "production",
    }
    assert isinstance(response.json()["transactions"], list)


def test_admin_transaction_history_route_is_bounded() -> None:
    response = client.get("/api/admin/transactions", params={"limit": 20})

    assert response.status_code == 200
    assert isinstance(response.json()["transactions"], list)

    invalid = client.get("/api/admin/transactions", params={"limit": 201})
    assert invalid.status_code == 422


def test_admin_settings_schema_exposes_typed_engine_and_security_fields() -> None:
    response = client.get("/api/admin/settings/schema")

    assert response.status_code == 200
    body = response.json()
    assert body["sections"]["engines"]["fields"]["python.port"]["type"] == "int"
    assert body["sections"]["security"]["fields"]["require_auth"]["type"] == "bool"


def test_admin_settings_rejects_unknown_or_badly_typed_values() -> None:
    response = client.put(
        "/api/admin/settings/engines",
        json={"values": {"python.port": "not-an-int"}},
    )

    assert response.status_code == 422


def test_admin_mode_plan_returns_resolved_plan_and_preflight() -> None:
    response = client.post("/api/admin/mode/plan", json={"mode": "solo"})

    assert response.status_code == 200
    body = response.json()
    assert body["plan"]["mode"] == "solo"
    assert body["plan"]["engines"][0]["id"] == "python"
    assert "can_activate" in body["preflight"]


def test_admin_engine_view_uses_the_same_runtime_plan() -> None:
    response = client.get("/api/admin/engines")

    assert response.status_code == 200
    assert any(engine["id"] == "python" for engine in response.json()["engines"])
    python = next(engine for engine in response.json()["engines"] if engine["id"] == "python")
    assert "runtime_available" in python
    assert isinstance(response.json()["runtimes"], list)


def test_admin_capabilities_report_local_fallbacks() -> None:
    response = client.get("/api/admin/capabilities")

    assert response.status_code == 200
    capabilities = {item["id"]: item for item in response.json()["capabilities"]}
    assert capabilities["python"]["status"] == "healthy"
    assert capabilities["redis"]["status"] == "disabled"
    assert "no network probe" in capabilities["redis"]["detail"].lower()


def test_admin_providers_return_redacted_settings_and_status() -> None:
    response = client.get("/api/admin/providers")

    assert response.status_code == 200
    body = response.json()
    assert body["settings"]["ai"]["default_provider"]
    assert any(item["id"] == "ollama" for item in body["providers"])
    assert all("api_key" not in item for item in body["providers"])


def test_admin_provider_update_validates_provider_policy() -> None:
    response = client.put(
        "/api/admin/providers/ai",
        json={"values": {"default_provider": "unknown-provider"}},
    )

    assert response.status_code == 422

    cloud = client.put(
        "/api/admin/providers/cloud-sync",
        json={"values": {"sync_interval_minutes": 0}},
    )
    assert cloud.status_code == 422


def test_admin_sync_status_is_offline_safe_when_remote_is_disabled() -> None:
    response = client.get("/api/admin/sync/status")

    assert response.status_code == 200
    status = response.json()["status"]
    assert status["remote_configured"] is False
    assert status["network_probe_performed"] is False


def test_admin_sync_push_reports_queued_fallback_without_remote() -> None:
    response = client.post("/api/admin/sync/push")

    assert response.status_code == 200
    assert response.json()["result"]["errors"] == 0
    assert response.json()["effective_status"] == "healthy"


def test_admin_extension_and_package_views_are_offline_safe() -> None:
    extensions = client.get("/api/admin/extensions/catalog")
    packages = client.get("/api/admin/packages")

    assert extensions.status_code == 200
    assert "extensions" in extensions.json()
    assert packages.status_code == 200
    assert "packages" in packages.json()


def test_admin_package_plan_reports_missing_exact_artifact() -> None:
    response = client.post(
        "/api/admin/packages/plan",
        json={
            "packages": [
                {"manager": "python", "name": "not-cached", "version": "1.0.0"}
            ],
            "offline": True,
        },
    )

    assert response.status_code == 200
    assert response.json()["can_apply"] is False
    assert response.json()["missing"][0]["name"] == "not-cached"


def test_admin_package_plan_supports_query_form() -> None:
    response = client.get(
        "/api/admin/packages/plan",
        params={"manager": "python", "name": "not-cached", "version": "1.0.0"},
    )

    assert response.status_code == 200
    assert response.json()["requirements"][0]["name"] == "not-cached"
