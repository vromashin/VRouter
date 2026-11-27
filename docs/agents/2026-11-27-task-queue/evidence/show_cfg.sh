#!/bin/bash
S="sudo -S -p '' "
for f in /opt/rms/vrp-api/appsettings.json /opt/rms/vrp-api/appsettings.Production.json \
         /opt/rms/vrp-workers/appsettings.json /opt/rms/vrp-workers/appsettings.Production.json; do
  echo "=== $f"
  python3 /tmp/showcfg.py "$f"
done
