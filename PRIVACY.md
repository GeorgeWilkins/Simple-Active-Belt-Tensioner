# Privacy

The **SABT** project and plugin will **never** require a _sign-in_, _registration_ or any _personal data_ from users.

If you are ever asked to provide such data by anyone claiming to be associated with the project, please ignore the request and notify the project author immediately.

## Internet Access & Automatic Updates

When first launched within _SimHub_, the **SABT** plugin will make a single web request to check the latest plugin version:

`GET https://sabt.georgewilkins.co.uk/version?current={version}`

Only the current plugin **version number** is submitted. No personal data is sent with this request and no binaries or other files are downloaded from that URL.

The response will be a small `JSON` string indicating the target **version number**, and whether an update is recommended:
```json
{ "target": "v1.2.3", "shouldUpdate": true }
```

If the response indicates a newer version should be downloaded, the plugin will make a request to the **official GitHub repository** to download the target version:

`GET https://raw.githubusercontent.com/GeorgeWilkins/Simple-Active-Belt-Tensioner/refs/tags/{version}/Software/SABT%20SimHub%20Plugin.zip`

We download _directly_ from GitHub for the greatest security and reliability; ensuring that the plugin binaries come from a trusted source.

### What If I'm Offline?

If you are offline when the plugin starts, the initial request will fail silently and the plugin will function as normal. Internet access is not required for the plugin to operate correctly. You simply won't be prompted to update the plugin.

### Can I Disable This?

Yes, this functionality is toggled by the `Update Automatically` option under the `Preferences` tab. No web requests will be made by the plugin if this is disabled.

There is a `Check For Plugin Update` button on the first tab that you can use to manually trigger an automated update at any time, regardless of the `Update Automatically` preference.

## Logging

Requests to the version checking service are subject to temporary logging. This is a sample log entry:

`1797600000 123.123.123.123 v1.0.0 > v1.2.3`

This is the breakdown of the data logged:

`{Timestamp} {IP Address} {Current Version} > {Target Version}`

No personal data is submitted in these requests, so cannot be logged.

_All_ web servers log your **public IP address** whenever you make a request to them. This cannot be used to uniquely identify you as an individual. However it does provide approximate information about the origin of the request, such as the geographic region or network provider.

### What Can Be Extrapolated?

The logged data allows the project author to estimate the following:
- The total number of **SABT** builds that are active
- The countries in which **SABT** is being used (and which are most common)
- Which versions of the plugin are in use

This information is useful for identifying which regions are most important for BOM/sourcing considerations, and which localizations need to be prioritized.
