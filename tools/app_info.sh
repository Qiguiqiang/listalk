#!/usr/bin/env bash
# Prints AppInfo.kt for the given version. Used by build-android.sh and by the update check test.
cat <<EOF
package com.qi.phoneaudiobridge

/** Made by tools/app_info.sh from the VERSION file: the phone and the PC carry the same version. */
object AppInfo {
    const val ID = "com.qiguiqiang.listalk"
    const val VERSION = "$1"
}
EOF
