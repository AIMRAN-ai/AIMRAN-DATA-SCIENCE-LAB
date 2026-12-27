# AIMRAN Data Science Lab — R Engine entrypoint
# Boots the Plumber API defined in plumber_api.R and starts the HTTP listener.
#
# Port precedence (consistent across all AIMRAN engines):
#   CLI --port <n> / --port=<n>  >  AIMRAN_ENGINE_PORT env  >  default 8300
#
# Usage:
#   Rscript entrypoint.R --port 8300
#   AIMRAN_ENGINE_PORT=8300 Rscript entrypoint.R
#
# Note: run with the working directory set to r-engine/, because plumber_api.R
# sources its helpers via cwd-relative paths (source("R/statistics.R"), ...).

library(plumber)

# Parse and validate a port value, failing loudly (P3) and naming the source.
as_port <- function(raw, source) {
  port <- suppressWarnings(as.integer(raw))
  if (is.na(port) || port < 1L || port > 65535L) {
    stop(sprintf("%s value '%s' is not a valid TCP port (1-65535).", source, raw),
         call. = FALSE)
  }
  port
}

resolve_port <- function() {
  args <- commandArgs(trailingOnly = TRUE)

  # 1. CLI: --port <value>
  idx <- which(args == "--port")
  if (length(idx) > 0L) {
    if (idx[1] >= length(args)) {
      stop("--port flag was given without a value.", call. = FALSE)
    }
    return(as_port(args[idx[1] + 1L], "--port"))
  }

  # 1b. CLI: --port=<value>
  eq <- grep("^--port=", args, value = TRUE)
  if (length(eq) > 0L) {
    return(as_port(sub("^--port=", "", eq[1]), "--port"))
  }

  # 2. Environment
  env_port <- Sys.getenv("AIMRAN_ENGINE_PORT", unset = "")
  if (nzchar(env_port)) {
    return(as_port(env_port, "AIMRAN_ENGINE_PORT"))
  }

  # 3. Default
  8300L
}

port <- resolve_port()
cat(sprintf("📊 AIMRAN R Plumber Engine starting on :%d\n", port))

pr <- plumber::plumb("plumber_api.R")
pr$run(host = "127.0.0.1", port = port)
