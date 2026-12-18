; DSP Updater 1단 로더 진입점: C 런타임 초기화(c_int00) 없이 최소 설정 후 stage1_main
        .ref    _stage1_main
        .def    _s1_entry
        .sect   "s1entry"
_s1_entry:
        SETC    OBJMODE
        CLRC    AMODE
        SETC    M0M1MAP
        CLRC    PAGE0
        MOV     SP, #0x0400        ; M1 (ROM과 같은 스택 위치)
        MOVW    DP, #0
        CLRC    OVM
        SPM     0
        LCR     _stage1_main
_s1_hang:
        LB      _s1_hang
