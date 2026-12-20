import os
import shutil
from pathlib import PureWindowsPath


# WSL's launcher lives in System32 (and an App Execution Alias in WindowsApps). Running a workflow step
# through it keeps a handle on the working directory and does not run the step like the Linux runner.
WSL_LAUNCHER_DIRECTORIES = {"system32", "windowsapps"}


def posix_bash(search_path=None):
    """Return the first bash on the search path that is not a WSL launcher, or None."""
    entries = (os.environ.get("PATH", "") if search_path is None else search_path).split(os.pathsep)
    for directory in entries:
        if not directory or PureWindowsPath(directory).name.lower() in WSL_LAUNCHER_DIRECTORIES:
            continue
        found = shutil.which("bash", path=directory)
        if found:
            return found
    return None
