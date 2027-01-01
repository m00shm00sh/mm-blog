#!/bin/bash
dotnet test --collect:"XPlat Code Coverage"
covxml=$(ls -t $(find CsSsg.Test{,.{HtmlApi,JsonApi}}/TestResults/ -name coverage.cobertura.xml) | head -3 | tr \\n \;)
reportgenerator -reports:$covxml -targetdir:coveragereport -reporttypes:Html -filefilters:'-*/obj/*'
if [[ -t 1 ]] && command -v xdg-open >/dev/null 2>&1; then
    xdg-open coveragereport/index.html
else
    echo "Coverage report: coveragereport/index.html"
fi
