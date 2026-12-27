//! AIMRAN Data Science Lab — Rust Resource Engine
//! High-performance backend for resource monitoring, delta computation, and file I/O.

mod handlers;
mod pipe_transport;
mod models;
mod resource_monitor;

use anyhow::Context;
use axum::{
    Router,
    routing::{get, post},
};
use tower_http::cors::CorsLayer;
use tracing_subscriber::EnvFilter;

/// Resolve the listen port. Precedence (consistent across all AIMRAN engines):
/// CLI `--port <n>` / `--port=<n>` > `AIMRAN_ENGINE_PORT` env > default 8200.
fn resolve_port() -> anyhow::Result<u16> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut i = 0;
    while i < args.len() {
        let arg = &args[i];
        if arg == "--port" {
            let raw = args
                .get(i + 1)
                .context("--port flag was given without a value")?;
            return parse_port(raw, "--port");
        }
        if let Some(raw) = arg.strip_prefix("--port=") {
            return parse_port(raw, "--port");
        }
        i += 1;
    }
    match std::env::var("AIMRAN_ENGINE_PORT") {
        Ok(raw) => parse_port(&raw, "AIMRAN_ENGINE_PORT"),
        Err(_) => Ok(8200),
    }
}

fn parse_port(raw: &str, source: &str) -> anyhow::Result<u16> {
    raw.parse::<u16>()
        .with_context(|| format!("{source} value '{raw}' is not a valid TCP port (0-65535)"))
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    tracing_subscriber::fmt()
        .with_writer(std::io::stderr)
        .with_env_filter(EnvFilter::try_from_default_env().unwrap_or_else(|_| "info".into()))
        .init();

    let port = resolve_port()?;

    tracing::info!("🦀 AIMRAN Rust Resource Engine starting on :{port}");

    let app = Router::new()
        // Health
        .route("/health", get(handlers::health))
        // Resource monitoring
        .route("/api/resources/snapshot", get(handlers::resource_snapshot))
        .route("/api/resources/gpu", get(handlers::detect_gpu));
    // Portable clients only need resource monitoring. Keep arbitrary file operations
    // and browser cross-origin access off the bundled loopback listener.
    let app = if std::env::var("AIMRAN_PORTABLE").as_deref() == Ok("1") {
        app
    } else {
        app
        // Delta computation
        .route("/api/delta/compute", post(handlers::compute_delta))
        .route("/api/delta/apply", post(handlers::apply_delta))
        // Utilities
        .route("/api/util/hash", post(handlers::compute_hash))
        // File I/O
        .route("/api/io/parse-csv", post(handlers::parse_csv))
        .route("/api/io/convert", post(handlers::convert_file))
        .layer(CorsLayer::permissive())
    };

    if std::env::var("AIMRAN_PIPE").as_deref() == Ok("1") {
        return pipe_transport::serve(app).await;
    }

    let listener = tokio::net::TcpListener::bind(format!("127.0.0.1:{port}"))
        .await
        .with_context(|| {
            format!("failed to bind 127.0.0.1:{port} (is port {port} already in use?)")
        })?;
    axum::serve(listener, app)
        .await
        .context("axum server terminated unexpectedly")?;
    Ok(())
}

