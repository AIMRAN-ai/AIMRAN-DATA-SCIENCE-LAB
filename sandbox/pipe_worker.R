# Local JSON transport. No network listener or package mutation endpoints.
stopifnot(Sys.getenv("AIMRAN_PIPE") == "1")
suppressPackageStartupMessages(library(jsonlite))
suppressPackageStartupMessages(library(plumber))
source("R/statistics.R")
source("R/visualization.R")
source("R/packages.R")
input <- file("stdin", open = "r", encoding = "UTF-8")
dispatch <- function(request) {
  path <- request$path
  if (request$method == "GET") {
    if (path == "/health") return(list(status="healthy", engine="R Plumber Engine", version="0.1.0"))
    if (path == "/api/code/packages") return(list_packages())
    stop("unknown route")
  }
  data <- fromJSON(request$body)
  switch(path,
    "/api/profiling/profile" = profile_dataset(data$dataset_path),
    "/api/visualization/generate" = generate_chart(data$dataset_path, data$chart_type,
        data$x_column, data$y_column, data$title),
    "/api/statistics/correlation" = compute_correlation(data$dataset_path,
        if (is.null(data$method)) "pearson" else data$method),
    "/api/statistics/regression" = run_regression(data$dataset_path, data$target_column, data$feature_columns),
    "/api/statistics/ttest" = run_ttest(data$dataset_path, data$column_a, data$column_b, isTRUE(data$paired)),
    stop("unknown route"))
}
repeat {
  line <- readLines(input, n=1, warn=FALSE)
  if (!length(line)) break
  response <- tryCatch({
    invisible(capture.output(value <- dispatch(fromJSON(line))))
    list(status=200L, body=as.character(toJSON(value, auto_unbox=TRUE, null="null", digits=NA)))
  }, error=function(e) list(status=400L, body='{"error":"R request failed"}'))
  cat(toJSON(response, auto_unbox=TRUE), "\n", sep="")
  flush(stdout())
}

