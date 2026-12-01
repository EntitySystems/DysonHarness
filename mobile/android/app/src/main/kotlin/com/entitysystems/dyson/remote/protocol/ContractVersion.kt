package com.entitysystems.dyson.remote.protocol

enum class ContractCheck { Compatible, UpdateApp, UpdateDesktop }

/**
 * Version gate (C14): a different major is refused. The app's major is passed in (BuildConfig.API_MAJOR) so this stays
 * pure. A missing or unparseable server api counts as an older desktop.
 */
fun checkContract(serverApi: Int?, appMajor: Int): ContractCheck = when {
    serverApi == null -> ContractCheck.UpdateDesktop
    serverApi > appMajor -> ContractCheck.UpdateApp
    serverApi < appMajor -> ContractCheck.UpdateDesktop
    else -> ContractCheck.Compatible
}
