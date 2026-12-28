#!/bin/bash
unset LD_PRELOAD FAKETIME FAKETIME_DONT_FAKE_MONOTONIC
exec /opt/pw-browsers/chromium "$@"
