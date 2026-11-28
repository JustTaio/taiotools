#!/usr/bin/env bash
# Usage: ./build.sh [Plugin...]   (no arguments builds all of them)
# MSBuildEnableWorkloadResolver=false works around a broken .NET workload set.
set -euo pipefail
cd "$(dirname "$0")"
plugins=("$@")
[ ${#plugins[@]} -eq 0 ] && plugins=(MountScaler MountTaxi LinerHonorific TimelineTheater NaturalPose)
for p in "${plugins[@]}"; do
    MSBuildEnableWorkloadResolver=false dotnet build "$p/$p.csproj" -c Release
done
