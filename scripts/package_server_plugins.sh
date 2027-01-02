#!/usr/bin/env bash
set -euo pipefail

package() {
  python3 scripts/package_server_plugin.py "src/messaging/$1/$1.csproj" --id "$2" --export "messaging:$2" --version "$3"
}

package AutoOrg.Messaging.Amqp amqp "$1"
package AutoOrg.Messaging.Aws aws "$1"
package AutoOrg.Messaging.AzureStorage azure-storage "$1"
package AutoOrg.Messaging.Kafka kafka "$1"
