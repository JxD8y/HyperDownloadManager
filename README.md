# HyperDownloadManager
![Build and Release](https://github.com/JxD8y/HyperDownloadManager/actions/workflows/release.yml/badge.svg)

A Windows download manager built with .NET, focused on keeping things fast, organized, and pleasant to look at.

I started this project because I wanted a download manager with a solid, reliable core and a UI that doesn't feel like it's stuck in 2005. It's still growing, but version 2 brings it a lot closer to what I originally had in mind.

## Screenshots

<!-- Replace the paths below with your own screenshots -->
<img width="2692" height="1504" alt="theme-view-v2" src="https://github.com/user-attachments/assets/f4c47c4f-acfa-4e6b-8550-57e827689098" />

## What's New in Version 2

Version 1 was mostly about getting the basics right and making sure the download engine itself was rock solid. Version 2 builds on that foundation with two big additions:

* **Multi-connection downloads:** Files can now be downloaded using multiple connections at once, making much better use of your bandwidth instead of relying on a single stream.
* **Containers:** A new way to group and manage your downloads. Instead of dumping everything into one giant list, you can create containers to categorize files, apply custom schedules, and set speed limits per container.
* **New UI:** Redesigned the UI to feel much smoother than before.
<img width="1509" height="757" alt="image" src="https://github.com/user-attachments/assets/bf4df039-6d91-4fec-8c18-a7aeebe2bed4" />


## Features

Alongside the new v2 stuff, HyperDownloadManager covers everything you'd expect from a daily-driver download manager:

* **Reliable core** built in .NET
* **Modern UI** designed for Windows
* **Containers** for categorizing, organizing, scheduling, and throttling groups of downloads
* **Multi-connection downloading** for faster speeds
* **Pause & resume** support
* **Download scheduling** so you can queue large files for later
* **Speed limiting** to keep downloads from hogging your connection
* **Queue management** to control how and when files download


## Current Limitations

Keeping things transparent about what's not here yet:

* **Windows only** for now.
* **HTTP/HTTPS only** — protocols like FTP aren't supported yet.

## Installation

No installer needed. Just grab the latest build and run it:

1. Go to the [Releases](https://github.com/JxD8y/HyperDownloadManager/releases) page.
2. Download the latest `.zip` archive.
3. Extract it wherever you like.
4. Run `HyperDownloadManager.exe`.


## Feedback & Contributions

If you run into a bug, have an idea, or just want to say something broke, feel free to open an [Issue](https://github.com/JxD8y/HyperDownloadManager/issues). Pull requests are always welcome too.
# Contact
feel free to send your suggestions to me via [Telegram](https://t.me/KVMswitch)
