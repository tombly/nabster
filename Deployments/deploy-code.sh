if [ -z "$1" ]; then
    echo "Usage: deploy-code.sh <resource_name>"
    exit 1
fi

resource_group=$1
function_app="$1-flex"
key_vault="$1-keyvault"

echo "Deploying to $function_app..."

cd ../Nabster.Server
dotnet clean --configuration Release /property:GenerateFullPaths=true /consoleloggerparameters:NoSummary
dotnet publish --configuration Release /property:GenerateFullPaths=true /consoleloggerparameters:NoSummary
cd bin/Release/net10.0/publish/
zip functions.zip . -r
az functionapp deployment source config-zip -g $resource_group -n $function_app --src functions.zip 
rm functions.zip
cd ../../../../../Deployments

# The Logic App calls the function with the app's default function key, which it reads from the
# vault's FunctionAppKey. A new app's key exists only once its code is running, so it is copied
# here, and only when it differs. Neither value is printed.
key=""
for attempt in 1 2 3 4 5 6; do
    key=$(az functionapp keys list -g $resource_group -n $function_app --query functionKeys.default -o tsv 2>/dev/null | tr -d '\r\n')
    [ -n "$key" ] && break
    sleep 10
done
if [ -z "$key" ]; then
    echo "Couldn't read the function key; FunctionAppKey not updated." >&2
    exit 1
fi
current=$(az keyvault secret show --vault-name $key_vault -n FunctionAppKey --query value -o tsv 2>/dev/null | tr -d '\r\n')
if [ "$key" != "$current" ]; then
    key_file=$(mktemp)
    printf '%s' "$key" > "$key_file"
    az keyvault secret set --vault-name $key_vault -n FunctionAppKey --file "$key_file" -o none
    rm -f "$key_file"
    echo "FunctionAppKey updated."
fi
