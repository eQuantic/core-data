#!/usr/bin/env bash
# Pulls the images the integration suites start, before any suite runs.
#
# On the runners' Docker 29 the pull Testcontainers does on demand can end without the image, and it does not
# say so: the container is then created from an image that is not there, and the suite reports "No such image".
# Here a pull that fails stops the job with docker's own error. Keep the list in step with the fixtures.
set -euo pipefail

images=(
  postgres:15.1
  mysql:8.0
  mariadb:10.10
  mongo:7.0
  cassandra:4.1
  mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04
  mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-EN20261019
)

for image in "${images[@]}"; do
  docker pull --quiet "$image"
done
